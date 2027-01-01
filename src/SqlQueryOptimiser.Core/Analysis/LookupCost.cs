namespace SqlQueryOptimiser.Core.Analysis;

/// <summary>Logical page visits for distinct seek ranges and one clustered probe per candidate.</summary>
public sealed class LookupCost
{
    public long Rows { get; }
    public long IndexLeaves { get; }
    public long Descent { get; }
    private readonly IReadOnlyList<double>? points;
    public int Probes => points?.Count ?? 1;
    public int LookupDepth { get; }
    public long ScanPages { get; }

    private LookupCost(long rows, long leaves, int depth, int lookupDepth, long scanPages, IReadOnlyList<double>? points)
    {
        Rows = rows;
        IndexLeaves = leaves;
        this.points = points;
        Descent = (long)(depth - 1) * Probes;
        LookupDepth = lookupDepth;
        ScanPages = scanPages;
    }

    public static LookupCost? Create(IndexMetadata index, IndexMetadata clustered, IReadOnlyList<double>? points = null)
    {
        if (index.ApproximateRows is not > 0 || index.LeafPages is not > 0 ||
            index.Depth is not > 0 || clustered.Depth is not > 0 || clustered.LeafPages is not > 0)
            return null;

        return new(index.ApproximateRows.Value, index.LeafPages.Value, index.Depth.Value,
            clustered.Depth.Value, clustered.LeafPages.Value, points);
    }

    public long RangePages(long rows)
    {
        if (rows < 1 || rows > Rows) throw new ArgumentOutOfRangeException(nameof(rows));
        return RangePages(rows, Rows, IndexLeaves, points);
    }

    // Round up at average leaf density without overflowing a 64-bit product.
    internal static long RangePages(long rows, long total, long leaves, IReadOnlyList<double>? points = null)
    {
        if (points is not { Count: > 1 })
            return (long)(((Int128)rows * leaves + total - 1) / total);

        // Preserve the frequency distribution for hypothetical tipping-point row counts.
        // Even a missing key has to reach a leaf.
        var sum = points.Sum();
        return points.Sum(weight =>
        {
            var weightedRows = sum > 0 ? rows * (decimal)weight / (decimal)sum : (decimal)rows / points.Count;
            return Math.Max(1L, (long)Math.Ceiling(weightedRows / total * leaves));
        });
    }

    public Int128 SeekPages(long rows) => Descent + (Int128)RangePages(rows) + (Int128)rows * LookupDepth;

    public long? FirstCheaperScan()
    {
        if (SeekPages(Rows) <= ScanPages) return null;
        long low = 1, high = Rows;
        while (low < high)
        {
            var mid = low + (high - low) / 2;
            if (SeekPages(mid) > ScanPages) high = mid;
            else low = mid + 1;
        }
        return low;
    }
}
