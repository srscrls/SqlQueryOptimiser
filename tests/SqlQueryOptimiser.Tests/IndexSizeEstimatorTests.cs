using SqlQueryOptimiser.Core.Analysis;

namespace SqlQueryOptimiser.Tests;

public class IndexSizeEstimatorTests
{
    private readonly IndexSizeEstimator estimator = new();
    private readonly IndexMetadata clustered = new("PK", "CLUSTERED", true, [new("Id")], [], null, false);
    private readonly IndexMetadata index = new("IX", "NONCLUSTERED", false, [new("Code")], [], null, false);

    private ObjectMetadata Table(long rows) => new(new("Orders"), ObjectKind.Table,
        [new("Id", "int", false), new("Code", "int", false), new("Note", "nvarchar(20)", true)],
        [clustered, index], null, rows);

    [Theory]
    [InlineData(0, 0, 0, 0)]
    [InlineData(736, 1, 0, 1)]
    [InlineData(737, 2, 1, 2)]
    [InlineData(350336, 476, 1, 2)]
    [InlineData(350337, 477, 3, 3)]
    public void TreeBoundaries(long rows, int leaves, int branches, int depth)
    {
        var size = estimator.Estimate(Table(rows), index)!;
        Assert.Equal(9, size.LeafBytes);
        Assert.Equal(15, size.BranchBytes);
        Assert.Equal(736, size.RowsPerPage);
        Assert.Equal(476, size.Fanout);
        Assert.Equal(leaves, size.Leaves);
        Assert.Equal(branches, size.BranchPages);
        Assert.Equal(depth, size.Depth);
        Assert.Equal((leaves + branches) * 8192m, size.Bytes);
    }

    [Fact]
    public void IncludedColumnsAndUniqueLocatorOnlyAffectLeaves()
    {
        var size = estimator.Estimate(Table(1000), index with { IsUnique = true, IncludedColumns = ["Note", "Id"] })!;
        Assert.Equal(36, size.LeafBytes);
        Assert.Equal(11, size.BranchBytes);
        Assert.True(size.VariableWidth);
        Assert.Empty(size.ImplicitColumns);
    }

    [Fact]
    public void HeapRowIdentifierAndFilteredCounts()
    {
        var size = estimator.Estimate(Table(9999) with { Indexes = [] }, index with { ApproximateRows = 1 })!;
        Assert.Equal(13, size.LeafBytes);
        Assert.Equal(19, size.BranchBytes);
        Assert.Equal(1, size.Leaves);
        Assert.Equal(["Heap RID"], size.ImplicitColumns);
    }

    [Theory]
    [InlineData(0, 16)]
    [InlineData(4.25, 21)]
    [InlineData(41, 36)]
    [InlineData(-1, 36)]
    [InlineData(double.NaN, 36)]
    public void SampledPayloadIsRoundedUpAndInvalidSamplesFallBack(double length, int bytes)
    {
        var table = Table(2000);
        table = table with { Columns = table.Columns.Select(c => c.Name == "Note" ? c with { AverageBytes = length } : c).ToArray() };
        var size = estimator.Estimate(table, index with { IncludedColumns = ["Note"] })!;
        Assert.Equal(bytes, size.LeafBytes);
        Assert.Equal(15, size.BranchBytes);
        Assert.Contains(bytes == 36 ? "fallback" : "sample", Assert.Single(size.WidthDetails));
    }

    [Fact]
    public void VariableKeysUseMeasuredBytesAtBothLevels()
    {
        var table = Table(1000);
        table = table with { Columns = table.Columns.Select(c => c with { AverageBytes = 6 }).ToArray() };
        var size = estimator.Estimate(table, index with { OrderedKeys = [new("Note")] })!;
        Assert.Equal(18, size.LeafBytes);
        Assert.Equal(24, size.BranchBytes);
        Assert.Single(size.WidthDetails);
    }

    [Fact]
    public void UsesMedianOfEligiblePeersWithoutUsingTheTarget()
    {
        var target = index with { LeafPages = 500, LeafUtilisation = 0.01 };
        var peer = index with { Name = "Peer", LeafPages = 15, LeafUtilisation = 0.7 };
        var table = Table(10000) with
        {
            Indexes = [clustered, target, peer, peer with { Name = "Other", LeafUtilisation = 0.9 },
                peer with { Name = "Tiny", LeafPages = 2 }, peer with { Name = "Disabled", IsDisabled = true },
                peer with { Name = "Filtered", FilterPredicate = "Code > 0" }, peer with { Name = "Invalid", LeafUtilisation = 2 }]
        };
        var size = estimator.Estimate(table, target)!;
        Assert.Equal(2, size.PeerCount);
        Assert.Equal(0.8, size.LeafUtilisation, 8);
        Assert.Equal(588, size.RowsPerPage);
        Assert.Equal(18, size.Leaves);
        Assert.Equal(1, estimator.Estimate(table with { ApproximateTableRows = 736 }, target)!.Leaves);
    }

    [Fact]
    public void SingleIndexUsesPackedFallbackButIsAPeerForNewIndexes()
    {
        var peer = index with { LeafPages = 30, LeafUtilisation = 0.5 };
        var table = Table(10000) with { Indexes = [clustered, peer] };
        Assert.Equal(14, estimator.Estimate(table, peer)!.Leaves);
        Assert.Equal(28, estimator.Estimate(table, peer with { Name = "New" })!.Leaves);
    }

    [Fact]
    public void MissingCountsOrKeyMetadataDoNotInventSizes()
    {
        Assert.Null(estimator.Estimate(Table(1) with { ApproximateTableRows = null }, index));
        Assert.Null(estimator.Estimate(Table(1), index with { OrderedKeys = [new("Unknown")] }));
        Assert.Null(estimator.Estimate(Table(1), clustered));
    }
}
