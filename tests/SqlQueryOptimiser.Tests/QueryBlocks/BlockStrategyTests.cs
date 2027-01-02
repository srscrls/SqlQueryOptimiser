using SqlQueryOptimiser.Core.Analysis;
using SqlQueryOptimiser.Infrastructure;
using SqlQueryOptimiser.ViewModels;

namespace SqlQueryOptimiser.Tests;

public class BlockStrategyTests
{
    private static async Task<BlockReport> Analyse(string sql)
    {
        var parsed = new ScriptDomQueryParser().Parse(sql);
        var expanded = await new ScriptDomQueryExpander(new QueryBlockTests()).ExpandAsync(parsed.Query!);
        return new ScriptDomDependencyAnalyser().Analyse(expanded).Query.Blocks;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReusedAggregateChargesOneBuildAndOneScanPerConsumer(bool thirdConsumer)
    {
        var report = await Analyse("""
            WITH c AS (SELECT Team, COUNT(*) AS n FROM People GROUP BY Team)
            SELECT a.n,b.n FROM c a JOIN c b ON a.Team=b.Team
            """ + (thirdConsumer ? " JOIN c z ON a.Team=z.Team" : ""));
        var block = report.Blocks[1];
        var stage = block.Strategies.Single(s => s.Strategy == BlockStrategy.Clustered);
        var inline = block.Strategies.Single(s => s.Strategy == BlockStrategy.Inline);
        var heap = block.Strategies.Single(s => s.Strategy == BlockStrategy.Heap);
        Assert.Equal(1, heap.Rank);
        Assert.Equal(stage.Reads - 1, heap.Reads);
        Assert.Equal(2, heap.Writes); // data and allocation map
        Assert.Equal(0, heap.SortWork);
        Assert.Equal(inline.Reads / block.References + 1 + block.References, stage.Reads);
        Assert.Equal(4, stage.Writes); // heap and index allocation units
        Assert.True(stage.SortWork > 0);
        Assert.Equal(8, stage.MemoryKb);
        Assert.Equal("Heap", block.BestStrategy);
        Assert.DoesNotContain("WITH c", inline.Sql);
        Assert.Equal(block.References, inline.Sql.Split("GROUP BY Team").Length - 1);
    }

    [Fact]
    public async Task DifferentConsumerPredicatesCanSeekIndependentlyOnlyWhenInline()
    {
        var report = await Analyse("""
            WITH c AS (SELECT Id, Label FROM People)
            SELECT a.Label,b.Label FROM c a JOIN c b ON a.Label=b.Label WHERE a.Id=1 AND b.Id=2
            """);
        var options = report.Blocks[1].Strategies;
        Assert.Equal(BlockStrategy.Inline, options[0].Strategy);
        Assert.Equal(1, options[0].Rank);
        Assert.True(options[0].Reads < options.Single(s => s.Strategy == BlockStrategy.Preserve).Reads);
    }

    [Fact]
    public async Task PreserveFiltersBeforeTopAndDoesNotInventAnOrdering()
    {
        var report = await Analyse("SELECT d.k FROM (SELECT Id AS k FROM People) d WHERE d.k=1");
        var options = report.Blocks[1].Strategies;
        Assert.Equal(5, options.Count);
        var preserve = options.Single(s => s.Strategy == BlockStrategy.Preserve);
        Assert.Contains("TOP (9223372036854775807)", preserve.Sql);
        Assert.Equal(2, preserve.Sql.Split("WHERE d.k=1").Length - 1);
        Assert.DoesNotContain("ORDER BY", preserve.Sql);
        Assert.Equal([1, 1, 3], options.Take(3).Select(s => s.Rank!.Value));
        Assert.True(preserve.Reads < 20);
        Assert.Equal(2, options[2].Writes);
    }

    [Fact]
    public async Task EachPreviewChangesOnlyOneBoundary()
    {
        var report = await Analyse("""
            WITH a AS (SELECT Id,Team FROM People), b AS (SELECT Team,COUNT(*) n FROM a GROUP BY Team)
            SELECT x.n FROM (SELECT n FROM b WHERE Team=3) x
            """);
        Assert.Empty(report.Blocks[0].Strategies);
        Assert.Equal(4, report.Blocks.Count);
        foreach (var block in report.Blocks.Skip(1))
        {
            Assert.Equal(5, block.Strategies.Count);
            Assert.All(block.Strategies, s => Assert.True(s.Available, s.Explanation));
            var stage = block.Strategies.Single(s => s.Strategy == BlockStrategy.Clustered);
            Assert.Equal("#sqo_" + block.Id, Assert.Single(stage.Plan!.Steps).Table);
            Assert.Equal(1, stage.Sql.Split("INTO [#sqo_").Length - 1);
            Assert.Equal(1, block.Strategies.Single(s => s.Strategy == BlockStrategy.Preserve).Sql.Split("TOP (9223372036854775807)").Length - 1);
        }
    }

    [Theory]
    [InlineData("SELECT p.Id FROM People p WHERE EXISTS(SELECT 1 FROM Teams t WHERE t.Team=p.Id)")]
    [InlineData("SELECT d.Id FROM (SELECT TOP (1) Id FROM People ORDER BY Id) d")]
    [InlineData("WITH c AS (SELECT NEWID() AS k FROM People) SELECT k FROM c")]
    public async Task UnsafeAlternativesHaveNoRankOrExecutablePreview(string sql)
    {
        var report = await Analyse(sql);
        Assert.All(report.Blocks[1].Strategies.Where(s => s.Strategy != BlockStrategy.Inline), s =>
        {
            Assert.Null(s.Rank);
            Assert.Null(s.Cost);
            Assert.False(s.Available);
            Assert.NotEmpty(s.Explanation);
        });
    }

    [Fact]
    public void UnknownSourceReadCostCannotWin()
    {
        var option = Assert.Single(BlockStrategyEstimator.Rank(
            [new(BlockStrategy.Inline, "SELECT 1", "Source")]));
        Assert.Null(option.Rank);
        Assert.Null(option.Cost);
    }

    [Fact]
    public async Task SelectionFollowsBlockChangesAndReset()
    {
        var vm = new QueryBlocksViewModel();
        vm.Load(await Analyse("SELECT x.Id FROM (SELECT Id FROM People) x"));
        Assert.Null(vm.Strategy);
        vm.Selected = vm.Blocks[1];
        Assert.Equal(1, vm.Strategy!.Rank);
        vm.Strategy = vm.Selected.Strategies.Last();
        Assert.NotNull(vm.Strategy.Plan);
        vm.Load(null);
        Assert.Null(vm.Strategy);
    }
}
