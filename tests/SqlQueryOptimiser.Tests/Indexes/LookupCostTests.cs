using SqlQueryOptimiser.Core.Analysis;
using SqlQueryOptimiser.ViewModels;

namespace SqlQueryOptimiser.Tests;

public class LookupCostTests
{
    private static readonly IndexMetadata Index = new("IX", "NONCLUSTERED", false, [new("City")],
        [], null, false, 1000, null, 100, 3);
    private static readonly IndexMetadata Clustered = new("PK", "CLUSTERED", true, [new("Id")],
        [], null, false, 1000, null, 33, 3);

    [Fact]
    public void FirstCheaperScanExcludesTieAndRoundsRangeUp()
    {
        var cost = LookupCost.Create(Index, Clustered)!;
        Assert.Equal((Int128)33, cost.SeekPages(10));
        Assert.Equal((Int128)37, cost.SeekPages(11));
        Assert.Equal(11L, cost.FirstCheaperScan());
    }

    [Fact]
    public void HandlesFirstRowAndNoCrossover()
    {
        Assert.Equal(1L, LookupCost.Create(Index, Clustered with { LeafPages = 1, Depth = 1 })!.FirstCheaperScan());
        Assert.Null(LookupCost.Create(Index with { Depth = 1, LeafPages = 1, ApproximateRows = 1 },
            Clustered with { LeafPages = 4 })!.FirstCheaperScan());
    }

    [Fact]
    public void LargeProductsRemainExact()
    {
        var cost = LookupCost.Create(Index with { ApproximateRows = long.MaxValue, LeafPages = long.MaxValue },
            Clustered with { LeafPages = long.MaxValue })!;
        Assert.Equal(long.MaxValue, cost.RangePages(long.MaxValue));
        Assert.Equal(long.MaxValue / 4 + 1, cost.FirstCheaperScan());
    }

    [Fact]
    public void MissingStatisticsDoNotProduceEstimates()
    {
        Assert.False(new TippingPointViewModel(Index, Clustered with { Depth = null }).Available);
        Assert.Null(LookupCost.Create(Index with { ApproximateRows = 0 }, Clustered));
        Assert.Null(LookupCost.Create(Index with { LeafPages = null }, Clustered));
    }

    [Fact]
    public void CalculatorReportsBoundaryAndValidatesInput()
    {
        var model = new TippingPointViewModel(Index, Clustered);
        Assert.Contains("Tie", model.Boundary);
        Assert.Contains("Scan wins", model.Result);
        model.Input = "9";
        Assert.Contains("Seek wins", model.Result);
        model.Input = "1001";
        Assert.Contains("Enter", model.Result);
        model.Input = "0";
        Assert.Contains("Enter", model.Result);
    }
}
