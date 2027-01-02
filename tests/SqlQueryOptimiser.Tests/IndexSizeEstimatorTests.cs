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

    [Fact]
    public void MissingCountsOrKeyMetadataDoNotInventSizes()
    {
        Assert.Null(estimator.Estimate(Table(1) with { ApproximateTableRows = null }, index));
        Assert.Null(estimator.Estimate(Table(1), index with { OrderedKeys = [new("Unknown")] }));
        Assert.Null(estimator.Estimate(Table(1), clustered));
    }
}
