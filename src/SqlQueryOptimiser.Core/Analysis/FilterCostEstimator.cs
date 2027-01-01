namespace SqlQueryOptimiser.Core.Analysis;

public sealed record IndexCost(string Index, bool Seek, bool Lookup, bool Heap,
    long? RowsRead, long? LookupRows, long? IndexPages, decimal? LookupPages)
{
    public int? Probes { get; init; }
    public IndexUnion? Union { get; init; }
    public decimal? Pages => IndexPages + LookupPages;
}

public sealed record FilterEstimate(long? TableRows, long? OutputRows, IReadOnlyList<IndexCost> Paths);

/// <summary>Compares single-index rowstore paths using equally weighted logical page visits.</summary>
public sealed class FilterCostEstimator(IIndexAnalyser analyser)
{
    public FilterEstimate Estimate(ObjectMetadata table, ObjectDependency dependency,
        IReadOnlyList<ColumnPredicate> filters, IReadOnlySet<string>? orColumns = null, long? orRows = null)
    {
        var indexes = table.Indexes.Where(i => !i.IsDisabled && i.FilterPredicate == null &&
            i.TypeDescription is "CLUSTERED" or "NONCLUSTERED" && i.OrderedKeys.Count > 0).ToArray();
        var clustered = indexes.FirstOrDefault(i => i.TypeDescription == "CLUSTERED");
        var count = table.ApproximateTableRows ?? clustered?.ApproximateRows ??
            indexes.Select(i => i.ApproximateRows).FirstOrDefault(n => n != null);

        // Merge bounds on a column before applying independence across distinct columns.
        var groups = filters.Distinct().GroupBy(f => f.Column).ToDictionary(g => g.Key, g => g.ToArray());
        var estimates = groups.ToDictionary(g => g.Key, g =>
        {
            if (g.Value.Any(f => f.Kind is PredicateKind.Unknown or PredicateKind.NonSargable or PredicateKind.Join))
                return null;
            if (g.Value.Length > 1 && g.Value.Any(f => f.Kind != PredicateKind.Range)) return null;
            return indexes.Where(i => i.OrderedKeys[0].Column == g.Key)
                .Select(i => analyser.Assess(i, [], g.Value, true))
                .OrderByDescending(a => a.UniquePoint).FirstOrDefault(a => a.EstimatedRows != null)?.EstimatedRows;
        });

        long? Rows(IEnumerable<string> columns)
        {
            var keys = columns.ToHashSet();
            var combined = orColumns != null && orColumns.IsSubsetOf(keys) ? orRows : null;
            // A partial OR cannot discard any rows before a lookup supplies the missing columns.
            if (orColumns != null) keys.ExceptWith(orColumns);
            if (combined == 0) return 0;
            if (count == 0 || keys.Any(k => estimates[k] == 0)) return 0;
            if (keys.Count == 0) return combined ?? count;
            if (indexes.Any(i => i.IsUnique && i.OrderedKeys.All(k => keys.Contains(k.Column) &&
                groups[k.Column] is [{ Kind: PredicateKind.Equality }]))) return 1;
            if (keys.Count == 1 && combined == null) return estimates[keys.Single()];
            if (count is not > 0) return null;
            decimal result = combined ?? count.Value;
            foreach (var key in keys)
            {
                if (estimates[key] is not long rows) return null;
                result *= Math.Min(1, (decimal)rows / count.Value);
            }
            return Math.Max(1, (long)Math.Round(result, MidpointRounding.AwayFromZero));
        }

        var paths = new List<IndexCost>();
        foreach (var index in indexes)
        {
            var missing = CoveringIndexes.Missing(table, index, dependency.Columns, StringComparer.Ordinal);
            var lookup = missing.Length > 0;
            var lookupRows = lookup ? Rows(groups.Keys.Except(missing)) : 0;
            int? lookupDepth = clustered == null ? 1 : clustered.Depth;
            decimal? lookupPages = lookupRows == 0 ? 0 :
                lookupDepth is > 0 ? (decimal?)lookupRows * lookupDepth : null;
            var heap = clustered == null;
            paths.Add(new(index.Name, false, lookup, heap, count, lookupRows, index.LeafPages, lookupPages));

            var seek = analyser.Assess(index, [], filters, true);
            if (seek.Potential != SeekPotential.Yes) continue;
            var prefix = seek.KeyPotential.Where(k => k.Value == SeekPotential.Yes).Select(k => k.Key).ToArray();
            var read = prefix.Length == 1 && seek.PointRows != null ? seek.EstimatedRows : Rows(prefix);
            if (lookup && seek.PointRows != null && groups.Count == 1)
            {
                lookupRows = read;
                lookupPages = read == 0 ? 0 : lookupDepth is > 0 ? (decimal?)read * lookupDepth : null;
            }
            var probes = seek.ProbeCount;
            long? pages = null;
            if (index.Depth is > 0 && index.LeafPages is > 0 && count is > 0 && read != null &&
                (probes == 1 || seek.PointRows != null))
            {
                var leaves = LookupCost.RangePages(Math.Clamp(read.Value, 1, count.Value), count.Value, index.LeafPages.Value, seek.PointRows);
                pages = leaves + (long)probes * (index.Depth.Value - 1);
            }
            paths.Add(new(index.Name, true, lookup, heap, read, lookupRows, pages, lookupPages) { Probes = probes });
        }
        return new(count, Rows(groups.Keys), paths.OrderBy(p => p.Pages == null).ThenBy(p => p.Pages)
            .ThenBy(p => p.Lookup).ThenByDescending(p => p.Seek).ThenBy(p => p.Index).ToArray());
    }
}
