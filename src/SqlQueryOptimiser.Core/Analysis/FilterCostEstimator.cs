namespace SqlQueryOptimiser.Core.Analysis;

public sealed record IndexCost(string Index, bool Seek, bool Lookup, bool Heap,
    long? RowsRead, long? LookupRows, long? IndexPages, decimal? LookupPages)
{
    public SeekAssessment? Assessment { get; init; }
    public int? Probes { get; init; }
    public IndexUnion? Union { get; init; }
    public IndexIntersection? Intersection { get; init; }
    public IReadOnlyList<IndexCost> Branches => Intersection?.Branches ?? Union?.Branches ?? [];
    public string Access => Intersection != null ? "Index intersection" : Union != null ? "Index union"
        : Seek ? "Seek" : "Scan";
    public decimal? Pages => IndexPages + LookupPages;
}

public sealed record FilterEstimate(long? TableRows, long? OutputRows, IReadOnlyList<IndexCost> Paths)
{
    public IReadOnlyDictionary<string, long?> PredicateRows { get; init; } = new Dictionary<string, long?>();
    public bool HasSeekPair { get; init; }
}

public sealed record IndexIntersection(IReadOnlyList<IndexCost> Branches, long MatchingRows);

/// <summary>Compares rowstore scans, seeks and pairwise intersections using equally weighted page visits.</summary>
public sealed class FilterCostEstimator(IIndexAnalyser analyser)
{
    private sealed record SeekInput(string LeadingKey, IndexCost Cost, string[] Missing);

    public FilterEstimate Estimate(ObjectMetadata table, ObjectDependency dependency,
        IReadOnlyList<ColumnPredicate> filters, IReadOnlySet<string>? orColumns = null, long? orRows = null)
    {
        var indexes = table.Indexes.Where(i => i.Eligible &&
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
            var exact = indexes.FirstOrDefault(i => !i.FilterRowsUnknown && i.MatchedFilter is [{ Operator: "=" } term] &&
                term.Column == g.Key && g.Value is [{ Kind: PredicateKind.Equality }] && i.ApproximateRows != null);
            if (exact != null) return exact.ApproximateRows;
            return indexes.Where(i => i.FilterPredicate == null && i.OrderedKeys[0].Column == g.Key)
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
            if (combined == null && indexes.FirstOrDefault(i => !i.FilterRowsUnknown && i.ApproximateRows != null &&
                i.MatchedFilter.Count == keys.Count && i.MatchedFilter.All(f => f.Operator == "=" &&
                    keys.Contains(f.Column) && groups[f.Column] is [{ Kind: PredicateKind.Equality }])) is { } exact)
                return exact.ApproximateRows;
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
        var inputs = new List<SeekInput>();
        var heap = clustered == null;
        int? lookupDepth = heap ? 1 : clustered!.Depth;
        decimal? LookupPages(long? rows) => rows == 0 ? 0 : lookupDepth is > 0 ? (decimal?)rows * lookupDepth : null;
        foreach (var index in indexes)
        {
            var missing = CoveringIndexes.Missing(table, index, dependency.Columns, StringComparer.Ordinal);
            var lookup = missing.Length > 0;
            var population = index.FilterPredicate == null ? count : index.ApproximateRows;
            long? Limit(long? value) => index.FilterPredicate == null || population == null ? value :
                Math.Min(value ?? population.Value, population.Value);
            var lookupRows = lookup ? Limit(Rows(groups.Keys.Except(missing))) : 0;
            paths.Add(new(index.Name, false, lookup, heap, population, lookupRows, index.LeafPages, LookupPages(lookupRows)));

            var seek = analyser.Assess(index, [], filters, true);
            if (seek.Potential != SeekPotential.Yes) continue;
            var prefix = seek.KeyPotential.Where(k => k.Value == SeekPotential.Yes).Select(k => k.Key).ToArray();
            var read = prefix.Length == 1 && seek.PointRows != null ? seek.EstimatedRows : Rows(prefix);
            if (index.FilterPredicate != null)
            {
                var withinSubset = prefix.All(k => index.MatchedFilter.Any(f => f.Column == k));
                read = seek.EstimatedRows ?? (withinSubset ? Limit(read) :
                    read != null && count > 0 && population != null
                        ? (long)Math.Ceiling(read.Value * (decimal)population.Value / count.Value) : null);
            }
            if (lookup && read != null && index.FilterPredicate != null) lookupRows = Math.Min(lookupRows ?? read.Value, read.Value);
            if (lookup && seek.PointRows != null && groups.Count == 1)
                lookupRows = read;
            var probes = seek.ProbeCount;
            long? pages = null;
            if (index.Depth is > 0 && index.LeafPages is > 0 && population is > 0 && read != null &&
                (probes == 1 || seek.PointRows != null))
            {
                var leaves = LookupCost.RangePages(Math.Clamp(read.Value, 1, population.Value), population.Value, index.LeafPages.Value, seek.PointRows);
                pages = leaves + (long)probes * (index.Depth.Value - 1);
            }
            var path = new IndexCost(index.Name, true, lookup, heap, read, lookupRows, pages, LookupPages(lookupRows))
                { Probes = probes, Assessment = seek };
            paths.Add(path);
            if (index.TypeDescription == "NONCLUSTERED" && pages != null && orColumns == null && groups.Count > 1)
                inputs.Add(new(index.OrderedKeys[0].Column, path, missing));
        }

        // Match row locators in memory. The pair can use columns from either leaf before fetching base rows.
        var hasSeekPair = false;
        foreach (var (first, second) in Pairs(inputs))
        {
            hasSeekPair = true;
            // A covering input can evaluate the other predicate directly.
            if (!first.Cost.Lookup || !second.Cost.Lookup) continue;
            var missing = first.Missing.Intersect(second.Missing, StringComparer.Ordinal).ToArray();
            if (Rows(groups.Keys.Except(missing)) is not long matches) continue;
            var lookup = missing.Length != 0;
            var lookups = lookup ? matches : 0;
            var a = first.Cost;
            var b = second.Cost;
            var pair = new IndexCost($"{a.Index} ∩ {b.Index}", true, lookup, heap,
                a.RowsRead + b.RowsRead, lookups, a.IndexPages + b.IndexPages, LookupPages(lookups))
            {
                Probes = a.Probes + b.Probes,
                Intersection = new([a, b], matches)
            };
            if (a.Pages <= pair.Pages || b.Pages <= pair.Pages) continue;
            paths.Add(pair);
        }
        return new(count, Rows(groups.Keys), paths.OrderBy(p => p.Pages == null).ThenBy(p => p.Pages)
            .ThenBy(p => p.Intersection != null).ThenBy(p => p.Lookup)
            .ThenByDescending(p => p.Seek).ThenBy(p => p.Index).ToArray()) { HasSeekPair = hasSeekPair, PredicateRows = estimates };
    }

    private static IEnumerable<(SeekInput, SeekInput)> Pairs(List<SeekInput> inputs)
    {
        var ordered = inputs.OrderBy(i => i.Cost.RowsRead).ThenBy(i => i.Cost.Index).ToArray();
        for (var i = 0; i < ordered.Length; i++)
            for (var j = i + 1; j < ordered.Length; j++)
                if (ordered[i].LeadingKey != ordered[j].LeadingKey)
                    yield return (ordered[i], ordered[j]);
    }
}
