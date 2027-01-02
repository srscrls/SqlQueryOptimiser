using SqlQueryOptimiser.Core.Analysis;
using SqlQueryOptimiser.Infrastructure;

namespace SqlQueryOptimiser.Tests;

public class CalibrationAndSearchTests
{
    private const string Nested = """
        WITH a AS (SELECT Id, Team FROM People),
             b AS (SELECT Team, COUNT(*) n FROM a GROUP BY Team)
        SELECT x.n FROM (SELECT n FROM b WHERE Team=3) x
        """;

    private static async Task<ExpandedQuery> Expand(string sql)
    {
        var parsed = new ScriptDomQueryParser().Parse(sql);
        return await new ScriptDomQueryExpander(new QueryBlockTests()).ExpandAsync(parsed.Query!);
    }

    [Fact]
    public void SubtractsScanAndSortCostsAndMarksUnmeasuredOperators()
    {
        var cpu = CpuProfile.FromMeasurements("local", new Dictionary<string,double>
        {
            ["Scan"]=0.2, ["Seek"]=0.6, ["Loop"]=1.6, ["Sort"]=0.7, ["Build"]=1.7, ["Hash"]=0.1
        });
        Assert.Equal(2, cpu.Access(1024,0,true), 6);
        Assert.Equal(5, cpu.Insert(1024,true), 6);
        Assert.Equal(5, cpu.Loop(1024,0), 6);
        Assert.True(cpu.Samples.Single(s => s.Operation=="Hash").Fallback);
        Assert.Equal(0.2, cpu.MillisecondsPerUnit);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(double.NaN)]
    public void RejectsInvalidCalibrationBaseline(double scan)
    {
        Assert.Throws<InvalidOperationException>(() =>
            CpuProfile.FromMeasurements("local", new Dictionary<string,double> { ["Scan"]=scan }));
    }

    [Fact]
    public void TemporaryTreesAccountForRecordLocatorsBranchPagesAndAllocation()
    {
        var heap = TempStorage.Estimate(100000, 30, 8, BlockStrategy.Heap)!;
        var clustered = TempStorage.Estimate(100000, 30, 8, BlockStrategy.Clustered)!;
        var covering = TempStorage.Estimate(100000, 30, 8, BlockStrategy.Nonclustered)!;
        Assert.Equal(1, heap.AllocationPages);
        Assert.Equal(2, clustered.AllocationPages);
        Assert.Equal(0, heap.BuildReads);
        Assert.Equal(heap.HeapPages, clustered.BuildReads);
        Assert.True(covering.LeafPages > clustered.LeafPages);
        Assert.True(covering.BranchPages > 1);
        Assert.True(covering.Writes > clustered.Writes);
        Assert.Equal(0, TempStorage.Estimate(0, 32, 4, BlockStrategy.Heap)!.Writes);
        Assert.Null(TempStorage.Estimate(null, 32, 4, BlockStrategy.Heap));
    }

    [Fact]
    public async Task ThreeBlockSearchEnumeratesAllChoicesAndRanksFullPlans()
    {
        var cpu = CpuProfile.FromMeasurements("local", new Dictionary<string,double> { ["Scan"]=0.12 });
        var query = (await Expand(Nested)) with { Cpu=cpu };
        var search = new ScriptDomQueryBlockAnalyser().Analyse(query).Blocks.Search;
        Assert.True(search.Exhaustive);
        Assert.Equal(125, search.Evaluated);
        Assert.Equal(12, search.Plans.Count);
        Assert.Equal(1, search.Best!.Estimate.Rank);
        Assert.Equal(search.Plans.Min(p => p.Estimate.Cost), search.Best.Estimate.Cost);
        Assert.All(search.Plans, p => Assert.Equal((p.Estimate.CpuWork+p.Estimate.SortWork)*0.12,
            p.Estimate.EstimatedCpuMs));
    }

    [Fact]
    public async Task FullPreviewSetContainsEveryThreeBlockAssignment()
    {
        var report = new ScriptDomQueryBlockAnalyser(previewLimit: 125).Analyse(await Expand(Nested)).Blocks;
        Assert.Equal(125, report.Search.Plans.Select(p => p.Choices).Distinct().Count());
        Assert.Contains(report.Search.Plans, p => p.Estimate.Plan?.Steps.Count == 3);
    }

    [Fact]
    public async Task MultipleTemporaryBoundariesUsePriorLoadsAndReverseCleanup()
    {
        var query = await Expand(Nested);
        var report = new ScriptDomQueryBlockAnalyser().Analyse(query).Blocks;
        var targets = report.Blocks.Skip(1).ToArray();
        var map = targets.ToDictionary(b => b.Id, b => b.Strategies.Single(s =>
            s.Strategy == (b.Id == 3 ? BlockStrategy.Preserve : BlockStrategy.Heap)));
        var generated = new SqlMaterialisationPlanner().Build(query, report with { Materialisation=null }, null, map);
        var script = generated.Materialisation!.Sql;
        Assert.Equal(2, generated.Materialisation.Steps.Count);
        Assert.Contains("TOP (9223372036854775807)", script);
        Assert.Contains("SELECT * FROM [#sqo_2]", script);
        Assert.True(script.IndexOf("DROP TABLE [#sqo_4]",StringComparison.Ordinal) <
            script.IndexOf("DROP TABLE [#sqo_2]",StringComparison.Ordinal));
        var estimate = new WholeQueryEstimator(query, report, StringComparer.OrdinalIgnoreCase)
            .Estimate(map, new(BlockStrategy.Inline,script,""));
        Assert.True(estimate.TempKb > 0);
        Assert.Contains("Load #sqo_2", estimate.Explanation);
        Assert.Contains("Load #sqo_4", estimate.Explanation);
    }

    [Fact]
    public async Task LargerSearchIsBoundedAndIdentified()
    {
        var query = await Expand("SELECT z.Id FROM (SELECT y.Id FROM (SELECT x.Id FROM (SELECT t.Id FROM (SELECT Id FROM People) t) x) y) z");
        var search = new ScriptDomQueryBlockAnalyser().Analyse(query).Blocks.Search;
        Assert.False(search.Exhaustive);
        Assert.InRange(search.Evaluated, 1, 624);
        Assert.NotNull(search.Best);
    }
}
