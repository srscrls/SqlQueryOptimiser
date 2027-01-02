namespace SqlQueryOptimiser.Core.Analysis;

public sealed record IndexSize(long Rows, int LeafBytes, int BranchBytes, long Leaves, long BranchPages,
    int Depth, bool VariableWidth, IReadOnlyList<string> ImplicitColumns)
{
    public CompressionSample? Sample { get; init; }
    public double EffectiveLeafBytes => Sample?.LeafBytes ?? LeafBytes;
    public double EffectiveBranchBytes => Sample?.BranchBytes ?? BranchBytes;
    public double LeafUtilisation { get; init; } = 1;
    public int PeerCount { get; init; }
    public IReadOnlyList<string> WidthDetails { get; init; } = [];
    public int RowsPerPage => Capacity(EffectiveLeafBytes, LeafUtilisation);
    internal static int Capacity(double bytes, double utilisation) =>
        Math.Max(1, (int)(8096 * utilisation / (bytes + 2)));
    public int Fanout => (int)(8096 / (EffectiveBranchBytes + 2));
    public decimal Bytes => ((decimal)Leaves + BranchPages) * 8192;
}

public interface IIndexSizeEstimator
{
    IndexSize? Estimate(ObjectMetadata table, IndexMetadata index);
}

/// <summary>Optionally sampled nonclustered rowstore tree with a two-byte slot per record.</summary>
public sealed class IndexSizeEstimator : IIndexSizeEstimator
{
    public IndexSize? Estimate(ObjectMetadata table, IndexMetadata index)
    {
        if (index.TypeDescription != "NONCLUSTERED" || index.OrderedKeys.Count == 0 ||
            (index.ApproximateRows ?? table.ApproximateTableRows) is not long rows || rows < 0) return null;

        var clustered = table.Indexes.FirstOrDefault(i => i.TypeDescription == "CLUSTERED");
        var keys = index.OrderedKeys.Select(k => k.Column).ToArray();
        var locator = clustered?.OrderedKeys.Select(k => k.Column).Except(keys).ToArray() ?? [];
        var leaf = keys.Concat(locator).Concat(index.IncludedColumns).Distinct();
        var branch = index.IsUnique ? keys : keys.Concat(locator);
        var columns = table.Columns.ToDictionary(c => c.Name);
        var details = new List<string>();
        int Width(IEnumerable<string> names, bool interior)
        {
            var bytes = interior ? 7 : 1; // record header and optional six-byte child pointer
            int count = 0, vars = 0, bits = 0;
            double variableBytes = 0;
            var nullable = false;
            foreach (var name in names)
            {
                if (!columns.TryGetValue(name, out var column)) return 0;
                count++;
                nullable |= column.IsNullable;
                if (column.SqlType == "bit") { bits++; continue; }
                var width = MaxBytes(column);
                if (width == 0) return 0;
                if (column.VariableLength)
                {
                    vars++;
                    var measured = column.AverageBytes is >= 0 and <= 8000 && (width == -1 || column.AverageBytes <= width);
                    var length = measured ? column.AverageBytes!.Value : width == -1 ? 24 : (width + 1) / 2;
                    variableBytes += length;
                    if (!interior) details.Add($"{name} {length:N2} B ({(measured ? "sample" : "fallback")})");
                }
                else bytes += width;
            }
            if (!interior || !index.IsUnique)
            {
                if (clustered == null) { bytes += 8; count++; }
                else if (!clustered.IsUnique) { bytes += 4; count++; vars++; nullable = true; }
            }
            return bytes + (int)Math.Ceiling(variableBytes) + (bits + 7) / 8 + (nullable ? 2 + (count + 7) / 8 : 0)
                + (vars > 0 ? 2 + 2 * vars : 0);
        }

        var leafBytes = Width(leaf, false);
        var branchBytes = Width(branch, true);
        if (leafBytes is <= 0 or > 8060 || branchBytes is <= 0 or > 4046) return null;
        // A native sample includes compression metadata, prefix and dictionary storage.
        // Mixed partitions or unavailable measurements retain the ordinary width estimate.
        var sample = index.Compression is IndexCompression.Row or IndexCompression.Page &&
            index.CompressionSample is { Rows: > 0, LeafBytes: > 0 and <= 8094, BranchBytes: null or (> 0 and <= 4046) }
            ? index.CompressionSample : null;
        var effectiveLeaf = sample?.LeafBytes ?? leafBytes;
        var effectiveBranch = sample?.BranchBytes ?? branchBytes;
        // Exclude the target when estimating an existing index. A single leaf needs no slack.
        var peers = table.Indexes.Where(i => i.Name != index.Name && i.TypeDescription == "NONCLUSTERED" &&
            !i.IsDisabled && i.FilterPredicate == null && i.LeafPages >= 8 && i.LeafUtilisation is > 0 and <= 1)
            .Select(i => i.LeafUtilisation!.Value).Order().ToArray();
        var utilisation = peers.Length == 0 || rows <= IndexSize.Capacity(effectiveLeaf, 1) ? 1 :
            (peers[(peers.Length - 1) / 2] + peers[peers.Length / 2]) / 2;
        var leaves = DivideUp(rows, IndexSize.Capacity(effectiveLeaf, utilisation));
        var depth = leaves == 0 ? 0 : 1;
        long branches = 0;
        for (var pages = leaves; pages > 1;)
        {
            pages = DivideUp(pages, (int)(8096 / (effectiveBranch + 2)));
            branches += pages;
            depth++;
        }
        return new(rows, leafBytes, branchBytes, leaves, branches, depth, details.Count > 0,
            clustered == null ? ["Heap RID"] : locator.Except(index.IncludedColumns).ToArray())
        {
            Sample = sample,
            LeafUtilisation = utilisation,
            PeerCount = peers.Length,
            WidthDetails = details
        };
    }

    private static long DivideUp(long value, int divisor) => value == 0 ? 0 : (value - 1) / divisor + 1;


    internal static int MaxBytes(ColumnMetadata column)
    {
        if (column.MaxBytes is int length) return length;
        var type = column.SqlType.ToLowerInvariant().Split('(', ')');
        return type[0] switch
        {
            "bit" or "tinyint" => 1,
            "smallint" => 2,
            "date" => 3,
            "int" or "real" or "smallmoney" or "smalldatetime" => 4,
            "bigint" or "float" or "money" or "datetime" or "datetime2" or "timestamp" => 8,
            "uniqueidentifier" => 16,
            "char" or "varchar" or "binary" or "varbinary" or "nchar" or "nvarchar"
                when type.Length > 1 && int.TryParse(type[1], out var size) => type[0][0] == 'n' ? 2 * size : size,
            _ => 0
        };
    }
}
