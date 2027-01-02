using SqlQueryOptimiser.Core.Analysis;
using SqlQueryOptimiser.Infrastructure;
using SqlQueryOptimiser.ViewModels;

namespace SqlQueryOptimiser.Tests;

public class OrderingTests : IObjectCatalog
{
    private static IndexMetadata Nonclustered(params IndexKey[] keys) =>
        new("IX", "NONCLUSTERED", false, keys, ["Amount"], null, false, 10000, null, 200, 2, 100);

    private IndexMetadata index = Nonclustered(new IndexKey("Company"), new IndexKey("Item", true));
    public Task<ObjectMetadata?> FindAsync(ObjectName name, CancellationToken cancellationToken = default) =>
        Task.FromResult<ObjectMetadata?>(new(name, ObjectKind.Table,
            [new("Id", "int", false), new("Company", "int", false), new("Item", "int", false), new("Amount", "int", false)],
            [new("PK", "CLUSTERED", true, [new("Id")], [], null, false, 10000, null, 500, 3, 1), index], null, 10000));

    private async Task<DependencyAnalysis> Analyse(string sql)
    {
        var parsed = new ScriptDomQueryParser().Parse(sql);
        var query = await new ScriptDomQueryExpander(this).ExpandAsync(parsed.Query!);
        return new ScriptDomDependencyAnalyser().Analyse(query);
    }
    private static JoinPlan Plan(DependencyAnalysis a, params IndexRecommendation[] indexes) =>
        new IndexScenarioOptimiser(new IndexAnalyser()).Evaluate(a, indexes).Plan;

    [Theory]
    [InlineData("Company, Item DESC", "Forward", "None")]
    [InlineData("Company DESC, Item ASC", "Backward", "None")]
    [InlineData("Company, Item", "—", "Output")]
    [InlineData("Item DESC", "—", "Output")]
    [InlineData("1 DESC, 2 ASC", "Backward", "None")]
    [InlineData("Company, Item + 1", "—", "Output")]
    public async Task DirectionAppliesToEntireSequence(string order, string direction, string sort)
    {
        var analysis = await Analyse("SELECT Company,Item FROM Trades ORDER BY " + order);
        var choice = Plan(analysis).Ordering[0];
        Assert.Equal(direction, choice.Direction);
        Assert.Equal(sort, choice.Sort);
        Assert.Equal(sort == "None", choice.Comparisons == 0);
    }

    [Theory]
    [InlineData("Company=42", "None")]
    [InlineData("Company>42", "Output")]
    [InlineData("Company IN (1,2)", "Output")]
    public async Task OnlySinglePointRemovesPrefix(string filter, string sort)
    {
        var analysis = await Analyse($"SELECT Item FROM Trades WHERE {filter} ORDER BY Item");
        Assert.Equal(sort, Plan(analysis).Ordering[0].Sort);
    }

    [Fact]
    public async Task ImplicitClusteredKeyProvidesReverseOrderOnlyForNonuniqueIndex()
    {
        index = Nonclustered(new IndexKey("Company")) with { IncludedColumns = [] };
        const string sql = "SELECT Id FROM Trades WHERE Company=42 ORDER BY Id DESC";
        var a = await Analyse(sql);
        Assert.Equal("Backward", Plan(a).Ordering[0].Direction);
        Assert.DoesNotContain(new IndexRecommender(new IndexSizeEstimator()).Suggest(a), r => r.Purpose.StartsWith("ORDER BY"));
        index = index with { IsUnique = true };
        Assert.Equal("Output", Plan(await Analyse(sql)).Ordering[0].Sort);
    }

    [Fact]
    public async Task GroupPermutationAllowsStreamingAndReverseOrder()
    {
        var analysis = await Analyse("SELECT Item,Company AS Co,SUM(Amount) AS Total FROM Trades GROUP BY Item,Company ORDER BY Co DESC,Item");
        var plan = Plan(analysis);
        var best = plan.Ordering[0];
        Assert.True(best.Stream);
        Assert.Equal("Backward", best.Direction);
        Assert.Equal("None", best.Sort);
        Assert.Contains(plan.Ordering, a => a.Hash);
        var sql = new OptimisedSqlGenerator().Generate(analysis.Query, plan).Sql;
        Assert.Contains("ORDER GROUP", sql);
        Assert.Contains("ORDER BY", sql);
        Assert.Empty(new ScriptDomQueryParser().Parse(sql).Diagnostics);
    }

    [Fact]
    public async Task AggregateAliasStillRequiresSortingGroups()
    {
        var a = await Analyse("SELECT Company,SUM(Amount) AS Total FROM Trades GROUP BY Company ORDER BY Total DESC");
        var plan = Plan(a);
        Assert.True(plan.Ordering[0].Stream);
        Assert.Equal("Output", plan.Ordering[0].Sort);
        Assert.Equal(100, plan.Ordering[0].SortRows);
        Assert.True(plan.Ordering[0].MemoryKiB > 0);
    }

    [Fact]
    public async Task UnorderedAccessComparesHashToInputSort()
    {
        var a = await Analyse("SELECT Item,SUM(Amount) FROM Trades GROUP BY Item");
        var plan = Plan(a);
        Assert.True(plan.Ordering[0].Hash);
        Assert.Contains(plan.Ordering, p => p.Stream && p.Sort == "Input" && p.SortRows == 10000);
        Assert.Contains("HASH GROUP", new OptimisedSqlGenerator().Generate(a.Query, plan).Sql);
    }

    [Fact]
    public async Task MixedDirectionRecommendationCoversPayloadAndRemovesSort()
    {
        var a = await Analyse("SELECT Company,Item,Amount FROM Trades ORDER BY Company DESC,Item DESC");
        var candidate = Assert.Single(new IndexRecommender(new IndexSizeEstimator()).Suggest(a), r => r.Purpose.StartsWith("ORDER BY"));
        Assert.Contains("[Company] DESC, [Item] DESC", new IndexScriptGenerator().Generate(candidate));
        Assert.Contains("Amount", candidate.Index.IncludedColumns);
        Assert.Equal("Output", Plan(a).Ordering[0].Sort);
        Assert.Equal("None", Plan(a, candidate).Ordering[0].Sort);
        Assert.Equal(2, a.Query.ResolvedObjects.Single().Value.Indexes.Count);
    }

    [Fact]
    public async Task GroupRecommendationUsesEqualityThenOrderedGroupKeys()
    {
        var a = await Analyse("SELECT Item,Amount,COUNT_BIG(*) AS N FROM Trades WHERE Company=3 GROUP BY Item,Amount ORDER BY Amount DESC,Item");
        var candidate = Assert.Single(new IndexRecommender(new IndexSizeEstimator()).Suggest(a), r => r.Purpose.StartsWith("GROUP BY"));
        Assert.Equal([new IndexKey("Company"), new IndexKey("Amount", true), new IndexKey("Item")], candidate.Index.OrderedKeys);
    }

    [Fact]
    public async Task OrderedCoveringIndexIsNotRecommendedAgain()
    {
        var a = await Analyse("SELECT Company,Item,Amount FROM Trades ORDER BY Company DESC,Item");
        Assert.Empty(new IndexRecommender(new IndexSizeEstimator()).Suggest(a));
    }

    [Fact]
    public async Task HashJoinLosesDriverOrdering()
    {
        var a = await Analyse("SELECT t.Company,SUM(x.Amount) AS Total FROM Trades t JOIN Items x ON t.Item=x.Id GROUP BY t.Company ORDER BY t.Company");
        var plan = Plan(a);
        Assert.Equal("Hash join", plan.Steps[1].Algorithm);
        Assert.DoesNotContain(plan.Ordering, p => p.Sort == "None");
    }

    [Fact]
    public async Task NarrowerUnorderedScanBeatsMoreExpensiveOrderedScan()
    {
        var a = await Analyse("SELECT Id FROM Trades ORDER BY Id");
        var plan = Plan(a);
        Assert.Equal("IX", plan.Ordering[0].Index);
        Assert.Equal("Output", plan.Ordering[0].Sort);
        Assert.Contains(plan.Ordering, p => p.Index == "PK" && p.Sort == "None");
    }

    [Fact]
    public async Task ViewModelResetsAlternatives()
    {
        var vm = new FilterCostsViewModel();
        vm.Load(new(await Analyse("SELECT Company FROM Trades ORDER BY Company"), []));
        Assert.Contains("ORDER BY", vm.OrderSummary);
        Assert.NotEmpty(vm.Plan.Ordering);
        vm.Load(null);
        Assert.Empty(vm.Plan.Ordering);
    }

    [Theory]
    [InlineData("SELECT Company,COUNT(*) FROM Trades GROUP BY ROLLUP(Company)")]
    [InlineData("SELECT Company+1,COUNT(*) FROM Trades GROUP BY Company+1")]
    [InlineData("SELECT DISTINCT Company FROM Trades ORDER BY Company")]
    [InlineData("SELECT ROW_NUMBER() OVER(ORDER BY Id) AS N FROM Trades ORDER BY Id")]
    public async Task UnsupportedShapesDoNotForceGrouping(string sql)
    {
        Assert.Null((await Analyse(sql)).Ordering);
    }
}
