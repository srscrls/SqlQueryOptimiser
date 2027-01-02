namespace SqlQueryOptimiser.Core.Analysis;

public sealed record IndexUnion(string Predicate, IReadOnlyList<IndexCost> Branches,
    IReadOnlyList<string> Keys, IReadOnlyList<string> Output, string? LookupIndex, long DistinctRows);

/// <summary>Compare independent seeks followed by in-memory duplicate elimination with ordinary access.</summary>
public sealed class IndexUnionEstimator(FilterCostEstimator estimator)
{
    public FilterEstimate Estimate(ObjectMetadata table, ObjectDependency dependency, AccessCondition[] filters)
    {
        var ordinary = estimator.Estimate(table, dependency, filters.SelectMany(f => f.Predicates).ToArray());
        var disjunctions = filters.Where(f => f.Alternatives.Count > 1).ToArray();
        if (disjunctions is not [var either] || ordinary.TableRows is not > 0) return ordinary;
        var count = ordinary.TableRows.Value;
        var residual = filters.Where(f => f != either).SelectMany(f => f.Predicates).ToArray();
        var branchColumns = either.Predicates.Select(p => p.Column).ToHashSet();
        if (residual.Any(p => branchColumns.Contains(p.Column))) return ordinary;

        var branches = either.Alternatives.Select(a => estimator.Estimate(table, dependency, a)).ToArray();
        if (branches.Any(b => b.OutputRows == null)) return ordinary;
        // P(A or B) = 1 - P(not A) * P(not B). Apply other filters only after deduplication.
        var unmatched = branches.Aggregate(1m, (p, b) => p * (1 - (decimal)Math.Min(count, b.OutputRows!.Value) / count));
        var distinct = (long)Math.Round(count * (1 - unmatched), MidpointRounding.AwayFromZero);
        ordinary = estimator.Estimate(table, dependency, filters.SelectMany(f => f.Predicates).ToArray(),
            branchColumns, distinct);
        var paths = ordinary.Paths.ToList();
        var clustered = table.Indexes.FirstOrDefault(i => i.TypeDescription == "CLUSTERED" && !i.IsDisabled);
        var keys = clustered is { IsUnique: true } ? clustered.OrderedKeys.Select(k => k.Column).ToArray() : [];
        var required = dependency.Columns.Where(c => !branchColumns.Contains(c.Name) ||
            c.Uses.Any(u => u != ColumnUse.Filter)).ToArray();
        var outputColumns = table.Columns.Select(c => c.Name)
            .Where(c => keys.Contains(c) || required.Any(r => r.Name == c)).ToArray();
        var covering = CoveringIndexes.Find(table, required, StringComparer.Ordinal).ToHashSet();
        // The generated union moves its branch conditions inside a derived table.
        // A filter proved only by the outer WHERE cannot justify a hint inside a branch.
        var unfiltered = table.Indexes.Where(i => i.FilterPredicate == null).Select(i => i.Name).ToHashSet();
        var candidates = branches.Select(b => b.Paths.Where(p => p.Seek && p.IndexPages != null && unfiltered.Contains(p.Index))
            .OrderBy(p => p.IndexPages).ThenBy(p => p.Index).ToArray()).ToArray();

        if (candidates.All(c => c.Length > 0))
        {
            var cheapest = candidates.Select(c => c[0]).ToArray();
            bool Covers(IndexCost c) => required.Length == 0 || covering.Contains(c.Index);
            var lookup = !cheapest.All(Covers);
            Add(cheapest, lookup);
            if (lookup && candidates.All(c => c.Any(Covers)))
                Add(candidates.Select(c => c.First(Covers)).ToArray(), false);
        }

        return ordinary with { Paths = paths.OrderBy(p => p.Pages == null).ThenBy(p => p.Pages)
            .ThenBy(p => p.Lookup).ToArray() };

        void Add(IndexCost[] chosen, bool lookup)
        {
            var depth = clustered == null ? 1 : clustered.Depth;
            var lookupRows = lookup ? distinct : 0;
            decimal? lookups = lookupRows == 0 ? 0 : depth is > 0 ? (decimal)lookupRows * depth : null;
            var union = new IndexUnion(either.Sql, chosen, keys, outputColumns, lookup ? clustered?.Name : null, distinct);
            paths.Add(new IndexCost(string.Join(" ∪ ", chosen.Select(c => c.Index)), true, lookup, clustered == null,
                chosen.Sum(c => c.RowsRead), lookupRows, chosen.Sum(c => c.IndexPages), lookups)
            {
                Probes = chosen.Sum(c => c.Probes), Union = union
            });
        }
    }
}
