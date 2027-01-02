using SqlQueryOptimiser.Core;
using SqlQueryOptimiser.Core.Analysis;
using SqlQueryOptimiser.Infrastructure;
using SqlQueryOptimiser.ViewModels;

namespace SqlQueryOptimiser.Tests;

public class AggregateJoinTests : IObjectCatalog
{
    private const string Sql = """
        SELECT c.Id, s.Title, h.Total FROM Clients c
        JOIN (SELECT t.OwnerId, t.ItemId, SUM(t.Amount) AS Total
              FROM Trades t GROUP BY t.OwnerId,t.ItemId) h ON h.OwnerId = c.Id
        JOIN Items s ON s.Id=h.ItemId WHERE c.Id=42
        """;

    private const string Nested = """
        SELECT c.Id, s.Title, h.Total FROM Clients c
        JOIN (SELECT v.OwnerId, t.ItemId, SUM(t.Amount) AS Total
              FROM Trades t JOIN Ownership v ON v.AccountId=t.AccountId
              GROUP BY v.OwnerId,t.ItemId) h ON h.OwnerId=c.Id
        JOIN Items s ON s.Id=h.ItemId WHERE c.Id=42
        """;

    [Fact]
    public async Task PushedAggregatePredicateRetainsParameter()
    {
        var parsed = new ScriptDomQueryParser().Parse(Sql.Replace("=42", "=@client"));
        var expanded = await new ScriptDomQueryExpander(this).ExpandAsync(parsed.Query!);
        var analysis = new ScriptDomDependencyAnalyser().Analyse(expanded with { Parameters = QueryParameters.Parse("@client=42") });
        var plan = Assert.IsType<JoinPlan>(analysis.Query.Blocks.AggregatePlan);
        Assert.Contains("t.OwnerId = @client", plan.AggregateSql);
        Assert.DoesNotContain("= 42", plan.AggregateSql);
    }

    private bool missing;
    private long itemPages = 500;
    public Task<ObjectMetadata?> FindAsync(ObjectName name, CancellationToken cancellationToken = default)
    {
        if (name.Name == "Ownership")
            return Task.FromResult<ObjectMetadata?>(new(name, ObjectKind.View, [], [],
                "CREATE VIEW Ownership AS SELECT c.Id AS OwnerId, a.Id AS AccountId FROM Accounts a JOIN Clients c ON c.Id=a.OwnerId", null));
        long rows = name.Name == "Trades" ? 10000 : 1000;
        long pages = name.Name == "Items" ? itemPages : 200;
        var indexes = new List<IndexMetadata> { new("PK", "CLUSTERED", true, [new("Id")], [], null, false, rows, null, pages, 3) };
        foreach (var column in new[] { "OwnerId", "ItemId", "AccountId" })
        {
            if (missing && column == "ItemId") continue;
            indexes.Add(new("IX_" + column, "NONCLUSTERED", false, [new(column)],
                new[] { "OwnerId", "ItemId", "AccountId", "Amount" }.Where(c => c != column).ToArray(), null, false, rows, null, 100, 2, 10));
        }
        return Task.FromResult<ObjectMetadata?>(new(name, ObjectKind.Table,
            new[] { "Id", "OwnerId", "ItemId", "AccountId", "Amount", "Title" }.Select(c => new ColumnMetadata(c, "int", false)).ToArray(),
            indexes, null, rows));
    }

    private async Task<DependencyAnalysis> Analyse(string sql)
    {
        var parsed = new ScriptDomQueryParser().Parse(sql);
        var expanded = await new ScriptDomQueryExpander(this).ExpandAsync(parsed.Query!);
        return new ScriptDomDependencyAnalyser().Analyse(expanded);
    }

    [Fact]
    public async Task PushesLiteralAndChargesGroupOnlyOnce()
    {
        var analysis = await Analyse(Sql);
        var vm = new FilterCostsViewModel();
        vm.Load(new DependencyReport(analysis, []));
        var plan = vm.Plan;
        Assert.Equal(4, vm.PlanRows.Count);
        Assert.True(plan.Ordering[0].Hash);
        Assert.Contains(plan.Ordering, o => o.Stream && o.Sort == "Input");
        Assert.Contains("HASH GROUP", plan.AggregateSql);
        var aggregate = Assert.Single(vm.PlanRows, row => row.IsGroup);
        Assert.Equal("", aggregate.DisplayIndex);
        Assert.Equal("    h › Trades t", vm.PlanRows[1].DisplayTable);
        Assert.Equal(1, plan.Steps[0].OutputRows);
        var group = Assert.Single(plan.Steps, s => s.IsAggregate);
        Assert.Equal(0, group.Pages);
        Assert.Equal(10, group.RowsRead);
        Assert.InRange(group.OutputRows, 9.9, 10);
        Assert.True(group.LoopPages < group.HashPages);
        Assert.Equal("Nested loops", plan.Steps[^1].Algorithm);
        Assert.Equal(plan.Pages, ComparisonResults.Estimates(analysis.Query, plan).Values.Sum(), 6);
        var sql = new OptimisedSqlGenerator().Generate(analysis.Query, plan).Sql;
        Assert.Contains("t.OwnerId = 42", sql);
        Assert.Contains("FORCE ORDER", sql);
        Assert.Contains("GROUP BY", sql);
        Assert.Contains("INNER LOOP JOIN", sql);
        Assert.Empty(new ScriptDomQueryParser().Parse(sql).Diagnostics);
    }

    [Fact]
    public async Task ProfilePreservesDerivedGroupAndNestedViewAliasScopes()
    {
        var analysis = await Analyse(Nested);
        var result = CardinalityProbes.Prepare(analysis);
        Assert.Empty(result.Diagnostics);
        Assert.Equal(["Query", "v"], result.Stages.Where(s => s.Operation == "Filter").Select(s => s.Scope));
        var group = Assert.Single(result.Stages, s => s.Operation == "Group by");
        Assert.Equal("h", group.Scope);
        Assert.Contains("GROUP BY [v].[OwnerId], [t].[ItemId]", group.CountSql);
        Assert.DoesNotContain("SUM(", result.Stages.Last().CountSql);
        Assert.DoesNotContain("FORCESEEK", result.Stages.Last().CountSql);
        Assert.Equal(analysis.Query.Blocks.AggregatePlan!.Steps.Last().OutputRows, result.Stages.Last().Estimated);
    }

    [Fact]
    public async Task ReversesExpandedViewAndPlacesTradesAfterOwner()
    {
        var analysis = await Analyse(Nested);
        var plan = Assert.IsType<JoinPlan>(analysis.Query.Blocks.AggregatePlan);
        Assert.Equal(new[] { "Clients c", "Clients c", "Accounts a", "Trades t" }, plan.Steps.Take(4).Select(s => s.Table));
        Assert.Contains("v.OwnerId = 42", plan.AggregateSql);
        Assert.Contains("a.OwnerId", plan.AggregateSql);
        Assert.Equal(2, plan.AggregateSql!.Split("c.Id = 42").Length - 1);
    }

    [Fact]
    public async Task SmallDimensionScansAfterGroup()
    {
        itemPages = 2;
        var plan = (await Analyse(Sql)).Query.Blocks.AggregatePlan!;
        Assert.Equal("Hash join", plan.Steps[^1].Algorithm);
        Assert.Equal(2, plan.Steps[^1].Pages);
        Assert.Contains("INNER HASH JOIN Items", plan.AggregateSql);
    }

    [Fact]
    public async Task UnknownDistinctCountDoesNotInventAPlan()
    {
        missing = true;
        Assert.Null((await Analyse(Sql)).Query.Blocks.AggregatePlan);
    }

    [Theory]
    [InlineData("WHERE c.Id=42", "WHERE c.Id>42")]
    [InlineData("WHERE c.Id=42", "WHERE c.Id=42 OR c.Id=43")]
    [InlineData("SELECT t.OwnerId", "SELECT TOP 1 t.OwnerId")]
    [InlineData("JOIN (SELECT", "LEFT JOIN (SELECT")]
    [InlineData("h.OwnerId = c.Id", "h.Total = c.Id")]
    public async Task UnsafeShapesKeepOriginalScope(string before, string after)
    {
        Assert.Null((await Analyse(Sql.Replace(before, after))).Query.Blocks.AggregatePlan);
    }

    [Fact]
    public void GroupsAreBoundedByInputAndDistinctCount()
    {
        Assert.Equal(0, AggregateCost.Groups(0, 5));
        Assert.Equal(1, AggregateCost.Groups(100, 1));
        Assert.Equal(1.5, AggregateCost.Groups(2, 2), 8);
        Assert.InRange(AggregateCost.Groups(10000, 5), 4.99, 5);
    }
}
