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
        var table = new ObjectMetadata(new("T"), ObjectKind.Table, [], indexes, null, indexes[0].ApproximateRows);
        var columns = predicates.Select(p => p.Column).Append("Payload").Distinct()
            .Select(c => new RequiredColumn(c, new HashSet<ColumnUse> { ColumnUse.Filter })).ToArray();
        return new FilterCostEstimator(new IndexAnalyser()).Estimate(table, new(new(1), columns, []), predicates);
    }

    [Fact]
    public void SkewedKeysPaySeparateDescentsAndCanMakeLookupsMoreExpensiveThanScanning()
    {
        var primary = Primary with { ApproximateRows = 19246, LeafPages = 1021 };
        var company = A with { ApproximateRows = 19246, LeafPages = 45,
            Histogram = [new(79, 67, 0, 0, 0), new(103, 16118, 0, 0, 0)] };
        var filter = new ColumnPredicate("A", PredicateKind.InList, "IN") { Values = ["103", "79"] };
        var covering = Estimate([primary, company with { IncludedColumns = ["Payload"] }], filter);
        Assert.Equal(16185L, covering.OutputRows);
        var best = covering.Paths[0];
        Assert.True(best.Seek);
        Assert.Equal(2, best.Probes);
        Assert.Equal(41L, best.IndexPages);
        Assert.Equal(45m, covering.Paths.Single(p => !p.Seek && p.Index == "A").Pages);

        var lookup = Estimate([primary, company], filter);
        Assert.Equal("PK", lookup.Paths[0].Index);
        var expensive = lookup.Paths.Single(p => p.Seek);
        Assert.Equal(16185L, expensive.LookupRows);
        Assert.Equal(48596m, expensive.Pages);
        var cost = LookupCost.Create(company, primary, [16118, 67])!;
        Assert.Equal((Int128)48596, cost.SeekPages(16185));
    }

    [Fact]
    public void MissingStatisticsStillShowProbeCountWithoutInventingPages()
    {
        var index = A with { AverageRowsPerLeadingValue = null };
        var result = Estimate([Primary, index], new ColumnPredicate("A", PredicateKind.InList, "IN")
            { Values = ["1", "2"] });
        var seek = result.Paths.Single(p => p.Seek);
        Assert.Equal(2, seek.Probes);
        Assert.Null(seek.Pages);
    }

    [Fact]
    public void ManyDistinctProbesCanLoseToACoveringScan()
    {
        var tiny = A with { LeafPages = 3, IncludedColumns = ["Payload"] };
        var result = Estimate([Primary, tiny], new ColumnPredicate("A", PredicateKind.InList, "IN")
            { Values = ["1", "2"] });
        Assert.Equal(3m, result.Paths[0].Pages);
        Assert.False(result.Paths[0].Seek);
        Assert.Equal(4m, result.Paths.Single(p => p.Seek).Pages);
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
        var intersection = result.Paths[0];
        Assert.Equal("A ∩ B", intersection.Index);
        Assert.Equal(17L, intersection.IndexPages);
        Assert.Equal(20L, intersection.LookupRows);
        Assert.Equal(77m, intersection.Pages);
        Assert.Equal(100m, result.Paths.Single(p => p.Index == "PK").Pages);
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
