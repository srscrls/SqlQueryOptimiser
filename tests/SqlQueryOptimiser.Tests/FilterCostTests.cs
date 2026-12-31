using SqlQueryOptimiser.Core.Analysis;

namespace SqlQueryOptimiser.Tests;

public class FilterCostTests
{
    private static readonly IndexMetadata Primary = new("PK", "CLUSTERED", true, [new("Id")], [],
        null, false, 1000, null, 100, 3);
    private static readonly IndexMetadata A = new("A", "NONCLUSTERED", false, [new("A")], [],
        null, false, 1000, null, 50, 2, 100);
    private static readonly IndexMetadata B = A with { Name = "B", OrderedKeys = [new("B")], AverageRowsPerLeadingValue = 200 };
    private static readonly ColumnPredicate EqualA = new("A", PredicateKind.Equality, "equality");
    private static readonly ColumnPredicate EqualB = new("B", PredicateKind.Equality, "equality");

    private static FilterEstimate Estimate(IndexMetadata[] indexes, params ColumnPredicate[] predicates)
    {
        var table = new ObjectMetadata(new("T"), ObjectKind.Table, [], indexes, null, 1000);
        var columns = predicates.Select(p => p.Column).Append("Payload").Distinct()
            .Select(c => new RequiredColumn(c, new HashSet<ColumnUse> { ColumnUse.Filter })).ToArray();
        return new FilterCostEstimator(new IndexAnalyser()).Estimate(table, new(new(1), columns, []), predicates);
    }

    [Fact]
    public void MissingFilterRequiresLookupBeforeFinalReduction()
    {
        var result = Estimate([Primary, A, B], EqualA, EqualB);
        Assert.Equal(20L, result.OutputRows);
        var seek = result.Paths.Single(p => p.Index == "A" && p.Seek);
        Assert.Equal(100L, seek.RowsRead);
        Assert.Equal(100L, seek.LookupRows);
        Assert.Equal(306m, seek.Pages);
        Assert.Equal("PK", result.Paths[0].Index);
        Assert.Equal(100m, result.Paths[0].Pages);
    }

    [Fact]
    public void IncludedFilterReducesLookupsButCompositeKeyAlsoReducesLeafReads()
    {
        var included = A with { IncludedColumns = ["B"] };
        var composite = A with { Name = "AB", OrderedKeys = [new("A"), new("B")] };
        var result = Estimate([Primary, included, B, composite], EqualA, EqualB);
        var seek = result.Paths.Single(p => p.Index == "A" && p.Seek);
        Assert.Equal(100L, seek.RowsRead);
        Assert.Equal(20L, seek.LookupRows);
        Assert.Equal(66m, seek.Pages);
        Assert.Equal("AB", result.Paths[0].Index);
        Assert.Equal(62m, result.Paths[0].Pages);
    }

    [Fact]
    public void RepeatedKeyBoundsUseOneHistogramRange()
    {
        var stats = A with { Histogram = [new(1, 100, 0, 0, 0), new(2, 900, 0, 0, 0)] };
        var result = Estimate([Primary, stats],
            new("A", PredicateKind.Range, "lower", new(BoundKind.GreaterEqual, "1")),
            new("A", PredicateKind.Range, "upper", new(BoundKind.Less, "2")));
        Assert.Equal(100L, result.OutputRows);
    }

    [Fact]
    public void MissingStatisticsKeepCostsUnknownAndExcludeIneligibleIndexes()
    {
        var result = Estimate([Primary, A with { AverageRowsPerLeadingValue = null },
            A with { Name = "Disabled", IsDisabled = true }, A with { Name = "Filtered", FilterPredicate = "A=1" }], EqualA);
        Assert.Null(result.OutputRows);
        Assert.Equal(3, result.Paths.Count);
        Assert.Equal(100m, result.Paths[0].Pages);
        Assert.Null(result.Paths.Single(p => p.Seek).Pages);
    }

    [Fact]
    public void HeapLookupAndCoveringScanAreComparedEvenWhenSeekIsPossible()
    {
        var result = Estimate([A], EqualA);
        Assert.Equal(106m, result.Paths[0].Pages);
        Assert.True(result.Paths[0].Heap);
        var tiny = A with { LeafPages = 1, IncludedColumns = ["Payload"] };
        var best = Estimate([tiny], EqualA).Paths[0];
        Assert.False(best.Seek);
        Assert.Equal(1m, best.Pages);
    }
}
