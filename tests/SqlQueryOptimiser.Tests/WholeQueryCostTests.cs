using SqlQueryOptimiser.Core;
using SqlQueryOptimiser.Core.Analysis;
using SqlQueryOptimiser.Infrastructure;
using SqlQueryOptimiser.ViewModels;

namespace SqlQueryOptimiser.Tests;

public class WholeQueryCostTests : IObjectCatalog
{
    private const string Nested = """
        WITH Customers(k,region) AS (SELECT Id,RegionId FROM People),
        Totals AS (SELECT PersonId, COUNT(*) AS n FROM Orders GROUP BY PersonId)
        SELECT d.k, d.n FROM
          (SELECT c.k,t.n,c.region AS area FROM Customers c JOIN Totals t ON c.k=t.PersonId) d
        WHERE d.area=2
        """;

    public Task<ObjectMetadata?> FindAsync(ObjectName name, CancellationToken cancellationToken = default)
    {
        var people = name.Name == "People";
        long rows = people ? 1000 : 100000;
        IndexMetadata Index(string label, string key, long pages, double frequency, long sampled) =>
            new(label, "NONCLUSTERED", false, [new(key)], people ? ["Id"] : [],
                null, false, rows, null, pages, 2, frequency) { Statistics = new(null,rows,sampled,0) };
        return Task.FromResult<ObjectMetadata?>(new(name,ObjectKind.Table,
            people ? [new("Id","int",false),new("RegionId","int",false),new("Unused","int",true)]
                : [new("PersonId","int",false)],
            people ? [Index("Regions","RegionId",20,3,1000)] :
                [Index("Sample","PersonId",550,500,10000),Index("Full","PersonId",500,100,100000)],
            null,rows));
    }

    private async Task<BlockReport> Analyse(string sql = Nested)
    {
        var parsed = new ScriptDomQueryParser().Parse(sql);
        var expanded = await new ScriptDomQueryExpander(this).ExpandAsync(parsed.Query!);
        return new ScriptDomDependencyAnalyser().Analyse(expanded).Query.Blocks;
    }

    [Fact]
    public async Task PredicateCrossesRenamedOutputsAndDrivesGroupedIndexProbes()
    {
        var report = await Analyse();
        var customers = report.Blocks.Single(b => b.Name == "Customers");
        var open = customers.Strategies.Single(s => s.Strategy == BlockStrategy.Inline);
        var barrier = customers.Strategies.Single(s => s.Strategy == BlockStrategy.Preserve);
        Assert.Contains("Seek Regions", open.Explanation);
        Assert.Contains("loops", open.Explanation);
        Assert.Contains("Scan Regions", barrier.Explanation);
        Assert.True(open.Reads < barrier.Reads);
        Assert.True(open.Reads > 2);
        Assert.Single(report.Blocks.SelectMany(b => b.Strategies)
            .Where(s => s.Strategy == BlockStrategy.Inline).Select(s => s.Reads).Distinct());
    }

    [Fact]
    public async Task PreferFullStatisticsAndChargeAggregationAtTheBoundary()
    {
        var totals = (await Analyse()).Blocks.Single(b => b.Name == "Totals");
        Assert.Equal(1000, totals.OutputRows);
        var open = totals.Strategies.Single(s => s.Strategy == BlockStrategy.Inline);
        var barrier = totals.Strategies.Single(s => s.Strategy == BlockStrategy.Preserve);
        Assert.Contains("stream aggregate", barrier.Explanation);
        Assert.Contains("hash", barrier.Explanation);
        Assert.Equal(502, barrier.Reads);
        Assert.True(open.CpuWork < barrier.CpuWork);
        Assert.True(open.Cost < barrier.Cost);
    }

    [Fact]
    public async Task TemporaryAlternativesBuildDifferentPhysicalStructures()
    {
        var options = (await Analyse()).Blocks.Single(b => b.Name == "Totals").Strategies;
        var heap = options.Single(s => s.Strategy == BlockStrategy.Heap);
        var clustered = options.Single(s => s.Strategy == BlockStrategy.Clustered);
        var covering = options.Single(s => s.Strategy == BlockStrategy.Nonclustered);
        Assert.DoesNotContain("CREATE ", heap.Sql);
        Assert.Contains("CREATE CLUSTERED INDEX", clustered.Sql);
        Assert.Contains("CREATE NONCLUSTERED INDEX", covering.Sql);
        Assert.Contains("INCLUDE ([n])", covering.Sql);
        Assert.True(covering.Writes > clustered.Writes);
        Assert.True(clustered.CpuWork > heap.CpuWork);
        Assert.True(clustered.SortWork > 0);
        Assert.All(options, s => Assert.Equal(s.Reads + s.Writes + s.CpuWork + s.SortWork, s.Cost));
    }

    [Fact]
    public async Task CoveringScanExcludesOtherAliasesAndUnusedColumns()
    {
        var report = await Analyse("""
            WITH c AS (SELECT PersonId, COUNT(*) n FROM Orders GROUP BY PersonId)
            SELECT p.Id, x.n, y.n FROM People p JOIN c x ON x.PersonId=p.Id JOIN c y ON y.PersonId=p.Id
            """);
        var inline = report.Blocks[1].Strategies.Single(s => s.Strategy == BlockStrategy.Inline);
        Assert.Equal(1020, inline.Reads);
        Assert.Contains("Scan Regions", inline.Explanation);
    }

    [Fact]
    public async Task FilteredDriverBoundsHashJoinTemporaryStorage()
    {
        var parsed = new ScriptDomQueryParser().Parse(Nested);
        var expanded = await new ScriptDomQueryExpander(this).ExpandAsync(parsed.Query!);
        var report = new ScriptDomQueryBlockAnalyser().Analyse(expanded).Blocks;
        var map = report.Blocks.Skip(1).ToDictionary(b => b.Id, b => b.Strategies.Single(s =>
            s.Strategy == (b.Name == "Totals" ? BlockStrategy.Preserve :
                b.Name == "d" ? BlockStrategy.Heap : BlockStrategy.Inline)));
        var result = new WholeQueryEstimator(expanded, report, StringComparer.OrdinalIgnoreCase)
            .Estimate(map, new(BlockStrategy.Inline, Nested, "Combined"));
        Assert.Contains("hash", result.Explanation);
        Assert.Equal(16, result.TempKb);
    }

    [Fact]
    public async Task ComparisonShowsWholeQueryEstimateOnce()
    {
        var option = (await Analyse()).Blocks[1].Strategies.First();
        var measured = new QueryMeasurement(5, 2, 4, new Dictionary<string,long> { ["People"] = 6 });
        var comparison = new ComparisonResults(new(measured, measured), new Dictionary<string,double>(), option.Reads);
        Assert.Equal(option.Reads, comparison.Reads[0].Estimated);
        Assert.Null(comparison.Reads[1].Estimated);
    }

    [Fact]
    public void RowWorkRespondsToPredicateCountAndOperatorType()
    {
        Assert.True(OperatorCost.Access(100, 2, false) > OperatorCost.Access(100, 1, false));
        Assert.True(OperatorCost.Aggregate(100, false) > OperatorCost.Aggregate(100, true));
        Assert.True(OperatorCost.Insert(100, true) > OperatorCost.Insert(100, false));
        Assert.True(OperatorCost.Sort(200) > 2 * OperatorCost.Sort(100));
        Assert.Equal(0, OperatorCost.Sort(0));
    }
}
