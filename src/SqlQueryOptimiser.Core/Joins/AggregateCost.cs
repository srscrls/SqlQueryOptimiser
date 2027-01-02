namespace SqlQueryOptimiser.Core.Analysis;

/// <summary>Read estimates for a grouped block and its base table probes. No CPU or spill cost.</summary>
public static class AggregateCost
{
    // Expected occupied buckets from independent draws with replacement.
    public static double Groups(double rows, double distinct)
    {
        if (rows <= 0 || distinct <= 0) return 0;
        if (distinct <= 1 || rows <= 1) return Math.Min(rows, distinct);
        var occupied = distinct * (1 - Math.Pow(1 - 1 / distinct, rows));
        return Math.Clamp(occupied, 1, Math.Min(rows, distinct));
    }

    public static double? Frequency(ObjectMetadata table, string column, string? literal = null)
    {
        var indexes = Paths(table).Where(i => Leading(i, column))
            .OrderByDescending(i => i.Statistics?.Sampled).ThenByDescending(i => i.Statistics?.Updated).ToArray();
        if (indexes.Any(i => i.IsUnique && i.OrderedKeys.Count == 1)) return 1;
        if (literal != null)
            foreach (var index in indexes)
                if (HistogramEstimator.EqualityFrequency(index, literal) is > 0 and var rows) return rows;
        return indexes.Select(i => i.AverageRowsPerLeadingValue).FirstOrDefault(v => v > 0);
    }

    public static bool Leading(IndexMetadata index, string column) =>
        StringComparer.OrdinalIgnoreCase.Equals(index.OrderedKeys.FirstOrDefault()?.Column, column);

    private static IEnumerable<IndexMetadata> Paths(ObjectMetadata table) =>
        table.Indexes.Where(i => !i.IsDisabled && i.FilterPredicate == null &&
            i.TypeDescription is "CLUSTERED" or "NONCLUSTERED" && i.LeafPages > 0);

    public static JoinStep? Access(ObjectMetadata table, ObjectDependency dependency, string label,
        string? column, double probes, double matches, bool first, string condition)
    {
        var paths = Paths(table).ToArray();
        bool Covers(IndexMetadata index) => CoveringIndexes.Missing(table, index, dependency.Columns,
            StringComparer.OrdinalIgnoreCase).Length == 0;
        var scan = paths.Where(Covers).MinBy(i => i.LeafPages);
        if (scan == null || table.ApproximateTableRows is not > 0) return null;
        var total = table.ApproximateTableRows.Value;
        var clustered = paths.FirstOrDefault(i => i.TypeDescription == "CLUSTERED");
        double? loops = null;
        var chosen = scan;
        var access = "Scan";
        foreach (var index in paths.Where(i => column != null && Leading(i, column) && i.Depth > 0))
        {
            var cover = Covers(index);
            if (JoinEstimator.SeekPages(index, total, matches, !cover, clustered) is not double perProbe) continue;
            var cost = probes * perProbe;
            if (loops != null && loops <= cost) continue;
            loops = cost;
            if (cost > scan.LeafPages) continue;
            chosen = index;
            access = cover ? "Seek" : "Seek + lookup";
        }
        var seek = access != "Scan";
        return new JoinStep(0, dependency.Reference, label, first ? "Start" : seek ? "Nested loops" : "Hash join",
            chosen.Name, access, probes * matches, seek ? loops!.Value : scan.LeafPages!.Value,
            first ? null : loops, first ? null : scan.LeafPages, condition)
        { RowsRead = seek ? probes * matches : total };
    }
}
