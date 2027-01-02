using SqlQueryOptimiser.Core.Analysis;
using SqlQueryOptimiser.ViewModels;

namespace SqlQueryOptimiser.Tests;

public class StatisticsTests
{
    private static readonly IndexMetadata Index = new("IX_Code", "NONCLUSTERED", false, [new("Code")],
        [], null, false, 100, null, 25, 3, 10)
    {
        Histogram = [new(1, 10, 0, 0, 0), new(10, 50, 40, 8, 5)],
        Statistics = new(new(2025, 3, 2), 100, 25, 12)
    };
    private static readonly ObjectMetadata Table = new(new("Orders"), ObjectKind.Table, [new("Code", "int", false)],
        [Index], null, 100);

    [Theory]
    [InlineData("10", "EQ_ROWS", 50, 15)]
    [InlineData("6", "AVG_RANGE_ROWS", 5, 4)]
    public void HighlightsTheMatchingStepAndExplainsTheActualCost(string value, string source, int rows, int pages)
    {
        ColumnPredicate[] filters = [new("Code", PredicateKind.Equality, "test", new(BoundKind.Equal, value))];
        var estimate = new FilterCostEstimator(new IndexAnalyser()).Estimate(Table, new(new(1), [], []), filters);
        var cost = estimate.Paths.Single(c => c.Seek);
        var vm = new StatisticsViewModel(new(Table, Index, Cost: cost, Filters: estimate));
        Assert.Equal(2, Assert.Single(vm.Histogram, h => h.Matched).Number);
        Assert.Contains(source, vm.RowCalculation);
        Assert.Equal(rows, cost.RowsRead);
        Assert.Contains($"Estimated logical pages   {pages}", vm.PageCalculation);
        Assert.Contains("25%", vm.Sampling);
        Assert.Contains("100 / 10 = 10", vm.Density);
    }

    [Fact]
    public void ExplainsMultipleProbesAndLookups()
    {
        var seek = new IndexAnalyser().Assess(Index, [],
            [new("Code", PredicateKind.InList, "two values") { Values = ["1", "10"] }], true);
        var vm = new StatisticsViewModel(new(Table, Index, seek, Lookup: true));
        Assert.All(vm.Histogram, h => Assert.True(h.Matched));
        Assert.Contains("10 + 50", vm.RowCalculation);
        Assert.Contains("Lookup pages   60 × 1 = 60", vm.PageCalculation);
        Assert.Contains("Estimated logical pages   80", vm.PageCalculation);
    }

    [Fact]
    public void MissingStatisticsStayUnknown()
    {
        var index = Index with { Statistics = null, Histogram = [], AverageRowsPerLeadingValue = null };
        var vm = new StatisticsViewModel(new(Table, index));
        Assert.Empty(vm.Histogram);
        Assert.Contains("unavailable", vm.Sampling);
        Assert.Contains("Estimated logical pages   —", vm.PageCalculation);
        Assert.Null(new StatisticsSnapshot(null, 0, 0, null).SamplePercent);
    }
}
