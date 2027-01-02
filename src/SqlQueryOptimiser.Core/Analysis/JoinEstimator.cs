namespace SqlQueryOptimiser.Core.Analysis;

public static class JoinEstimator
{
    public static double? SeekPages(IndexMetadata index, double? total, double? rows, bool lookup, IndexMetadata? clustered)
    {
        if (index.FilterPredicate != null) total = index.ApproximateRows;
        if (index.Depth is not > 0 || index.LeafPages is not > 0 || total is not > 0 || rows == null ||
            (lookup && clustered != null && clustered.Depth is not > 0)) return null;
        var leaves = Math.Max(1, Math.Ceiling(rows.Value * index.LeafPages.Value / total.Value));
        return index.Depth.Value - 1 + leaves + (lookup ? rows.Value * (clustered?.Depth ?? 1) : 0);
    }

    /// <summary>Rows visited by one probe, before residual filtering. A scan visits the entire index.</summary>
    public static double? RowsRead(IndexMetadata index, AccessCondition join)
    {
        if (!index.Eligible || join.Join == null ||
            !join.Seeks.TryGetValue(index.Name, out var seek) || seek.Potential == SeekPotential.Unknown)
            return null;
        if (seek.Potential == SeekPotential.No || index.ApproximateRows == 0) return index.ApproximateRows;
        if (index.IsUnique && index.OrderedKeys.All(k => seek.ForColumn(k.Column) == SeekPotential.Conditional))
            return 1;
        return index.AverageRowsPerLeadingValue;
    }

    /// <summary>Average output per driving row before other filters. Assumes uniform, overlapping key domains.</summary>
    public static double? RowsPerSource(ExpandedQuery query, AccessCondition join)
    {
        if (join.Join == null || join.Source is not { } source || join.SourceColumns is not { Count: > 0 } keys ||
            join.Predicates.Count != keys.Count || join.Predicates.Any(p => p.Kind != PredicateKind.Join))
            return null;

        var target = query.ResolvedObjects[join.Target];
        var outer = join.Join != JoinKind.Inner;
        if (target.ApproximateTableRows == 0) return outer ? 1 : 0;
        var targetKeys = join.Predicates.Select(p => p.Column).ToArray();
        var frequency = Frequency(target, targetKeys);
        if (frequency == null) return null;

        var driver = query.ResolvedObjects[source];
        var average = frequency.Value;
        if (driver.ApproximateTableRows is > 0 and long sourceRows &&
            target.ApproximateTableRows is > 0 and long targetRows &&
            Frequency(driver, keys) is double sourceFrequency)
        {
            // target rows / max(distinct source keys, distinct target keys)
            average = Math.Min(average, targetRows * sourceFrequency / sourceRows);
        }
        return outer ? Math.Max(1, average) : average;
    }

    private static double? Frequency(ObjectMetadata table, IReadOnlyList<string> keys)
    {
        var indexes = table.Indexes.Where(i => !i.IsDisabled && i.FilterPredicate == null &&
            i.TypeDescription is "CLUSTERED" or "NONCLUSTERED" && i.OrderedKeys.Count > 0).ToArray();
        if (indexes.Any(i => i.IsUnique && i.OrderedKeys.All(k => keys.Contains(k.Column)))) return 1;
        if (keys.Count != 1) return null;
        return indexes.Where(i => i.OrderedKeys[0].Column == keys[0])
            .Select(i => i.AverageRowsPerLeadingValue).FirstOrDefault(n => n is > 0);
    }
}
