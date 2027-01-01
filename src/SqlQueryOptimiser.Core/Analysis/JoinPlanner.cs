namespace SqlQueryOptimiser.Core.Analysis;

public sealed record JoinStep(int Number, ReferenceId Reference, string Table, string Algorithm, string Index, string Access,
    double OutputRows, double Pages, double? LoopPages = null, double? HashPages = null, string? Condition = null)
{
    public IndexUnion? Union { get; init; }
    public IndexIntersection? Intersection { get; init; }
    public IReadOnlyList<IndexCost> Branches => Intersection?.Branches ?? Union?.Branches ?? [];
}

public sealed record JoinPlan(string Summary, IReadOnlyList<JoinStep> Steps)
{
    public double Pages => Steps.Sum(s => s.Pages);
}

/// <summary>Minimum logical reads for connected left-deep plans on a tree of equality joins.</summary>
public static class JoinPlanner
{
    private sealed record Input(int Bit, ReferenceId Reference, string Label, double Rows, double Total, IndexCost Access);
    private sealed record Edge(Input From, Input To, string Sql, double Selectivity, string Index,
        string Access, double ProbePages, bool Outer);
    private sealed record State(double Rows, double Pages, JoinStep[] Steps);

    public static JoinPlan Plan(DependencyAnalysis analysis, IReadOnlyDictionary<ReferenceId, FilterEstimate> costs)
    {
        var joins = analysis.Conditions.Where(c => c.Join != null).ToArray();
        var tables = analysis.Query.UnderlyingTables.ToArray();
        if (joins.Length == 0 && (tables.Length != 1 || !(analysis.Conditions.Any(c => c.Alternatives.Count > 0)
            || costs.Values.Any(c => c.HasSeekPair))))
            return new("No bound joins.", []);
        if (tables.Length > 12) return new("Join search supports up to 12 table references.", []);
        if (joins.Any(j => j.Join != JoinKind.Inner) && tables.Length != 2)
            return new("Multiple joins with outer-join dependencies require the original grouping.", []);
        if (joins.Any(j => j.Source == null || j.Predicates.Any(p => p.Kind != PredicateKind.Join)))
            return new("Only equality joins can be compared.", []);

        var inputs = new Dictionary<ReferenceId, Input>();
        var fallback = new List<string>();
        foreach (var table in tables)
        {
            var label = table.Name.Name + (table.Alias == null ? "" : $" {table.Alias}");
            if (!costs.TryGetValue(table.Id, out var cost) || cost.TableRows is not long total ||
                cost.Paths.FirstOrDefault(p => p.Pages != null) is not { } access)
                return new($"Missing row or page counts for {label}.", []);
            if (cost.OutputRows == null) fallback.Add(label);
            inputs.Add(table.Id, new(1 << inputs.Count, table.Id, label, cost.OutputRows ?? total, total, access));
        }

        var edges = new List<Edge>();
        foreach (var join in joins)
        {
            var from = inputs[join.Source!.Value];
            var to = inputs[join.Target];
            var reverse = edges.FirstOrDefault(e => e.From == to && e.To == from);
            var selectivity = reverse?.Selectivity ?? Selectivity(analysis, join, from, to);
            if (selectivity == null)
                return new($"No join key frequency for {join.Sql}.", []);
            var probe = Probe(analysis, join, to);
            edges.Add(new(from, to, join.Sql, selectivity.Value, probe.Index, probe.Access, probe.Pages,
                join.Join != JoinKind.Inner));
        }

        if (edges.Select(e => e.From.Bit | e.To.Bit).Distinct().Count() != inputs.Count - 1)
            return new("A single connected join tree is required.", []);

        var states = new State?[1 << inputs.Count];
        foreach (var input in inputs.Values)
        {
            if (edges.Any(e => e.Outer && e.To == input)) continue;
            var pages = (double)input.Access.Pages!.Value;
            states[input.Bit] = new(input.Rows, pages, [new(1, input.Reference, input.Label, "Start", input.Access.Index,
                Describe(input.Access), input.Rows, pages)
                { Union = input.Access.Union, Intersection = input.Access.Intersection }]);
        }

        // The same joined subset has the same cardinality in every order under independence.
        for (var mask = 1; mask < states.Length; mask++)
        {
            if (states[mask] is not { } current) continue;
            foreach (var edge in edges)
            {
                if ((mask & edge.From.Bit) == 0 || (mask & edge.To.Bit) != 0) continue;
                var next = mask | edge.To.Bit;
                var loops = current.Rows * edge.ProbePages;
                var hash = (double)edge.To.Access.Pages!.Value;
                var useLoops = loops <= hash;
                var pages = Math.Min(loops, hash);
                var total = current.Pages + pages;
                if (states[next] is { } prior && prior.Pages <= total) continue;
                var output = current.Rows * edge.To.Rows * edge.Selectivity;
                if (edge.Outer) output = Math.Max(current.Rows, output);
                var filterPath = !useLoops || edge.Access == Describe(edge.To.Access) ? edge.To.Access : null;
                var step = new JoinStep(current.Steps.Length + 1, edge.To.Reference, edge.To.Label,
                    useLoops ? "Nested loops" : "Hash join",
                    useLoops ? edge.Index : edge.To.Access.Index,
                    useLoops ? edge.Access : Describe(edge.To.Access), output, pages, loops, hash, edge.Sql)
                {
                    Union = filterPath?.Union, Intersection = filterPath?.Intersection
                };
                states[next] = new(output, total, [.. current.Steps, step]);
            }
        }

        if (states[^1] is not { } best) return new("No connected join order found.", []);
        var note = fallback.Count == 0 ? "" : $"  •  Unfiltered fallback for {string.Join(", ", fallback)}";
        return new($"Estimated logical pages  {best.Pages:N2}{note}", best.Steps);
    }

    private static double? Selectivity(DependencyAnalysis analysis, AccessCondition join, Input from, Input to)
    {
        if (from.Total == 0 || to.Total == 0) return 0;
        if (join.Predicates.Count == 1)
        {
            var sourceKey = join.SourceColumns![0];
            var targetKey = join.Predicates[0].Column;
            var left = Literal(analysis, join.Source!.Value, sourceKey);
            var right = Literal(analysis, join.Target, targetKey);
            if (left != null && right != null && left == right) return 1;
            if (left != null && right == null &&
                Matches(analysis, join.Target, targetKey, left) is double targetMatches)
                return targetMatches / to.Total;
            if (right != null && left == null &&
                Matches(analysis, join.Source.Value, sourceKey, right) is double sourceMatches)
                return sourceMatches / from.Total;
        }
        var inner = join with { Join = JoinKind.Inner };
        var forward = JoinEstimator.RowsPerSource(analysis.Query, inner);
        if (forward != null) return forward / to.Total;
        var reverse = inner with
        {
            Target = join.Source!.Value, Source = join.Target,
            SourceColumns = join.Predicates.Select(p => p.Column).ToArray(),
            Predicates = join.SourceColumns!.Select(c => new ColumnPredicate(c, PredicateKind.Join, "join")).ToArray()
        };
        return JoinEstimator.RowsPerSource(analysis.Query, reverse) / from.Total;
    }

    private static string? Literal(DependencyAnalysis analysis, ReferenceId id, string column) =>
        analysis.Conditions.Where(c => c.Target == id && c.Join == null)
            .SelectMany(c => c.Predicates)
            .FirstOrDefault(p => p.Column == column && p.Bound is { Kind: BoundKind.Equal, Literal: not null })
            ?.Bound?.Literal;

    private static double? Matches(DependencyAnalysis analysis, ReferenceId id, string column, string literal)
    {
        var indexes = analysis.Query.ResolvedObjects[id].Indexes.Where(i => !i.IsDisabled &&
            i.FilterPredicate == null && i.OrderedKeys.FirstOrDefault()?.Column == column &&
            i.TypeDescription is "CLUSTERED" or "NONCLUSTERED");
        foreach (var index in indexes.OrderByDescending(i => i.Histogram.Count))
        {
            if (index.IsUnique && index.OrderedKeys.Count == 1) return 1;
            if (HistogramEstimator.EqualityFrequency(index, literal) is double rows) return rows;
        }
        return null;
    }

    private static (string Index, string Access, double Pages) Probe(DependencyAnalysis analysis,
        AccessCondition join, Input target)
    {
        var table = analysis.Query.ResolvedObjects[join.Target];
        var dependency = analysis.Dependencies.First(d => d.Reference == join.Target);
        var clustered = table.Indexes.FirstOrDefault(i => i.TypeDescription == "CLUSTERED" && !i.IsDisabled);
        var best = (target.Access.Index, Describe(target.Access), (double)target.Access.Pages!.Value);
        foreach (var index in table.Indexes.OrderBy(i => i.LeafPages))
        {
            if (!join.Seeks.TryGetValue(index.Name, out var seek) || seek.Potential != SeekPotential.Conditional ||
                index.Depth is not > 0 || index.LeafPages is not > 0 || target.Total <= 0 ||
                JoinEstimator.RowsRead(index, join) is not double rows) continue;
            if (join.Predicates.Count == 1 &&
                Literal(analysis, join.Source!.Value, join.SourceColumns![0]) is string value &&
                HistogramEstimator.EqualityFrequency(index, value) is double matches)
                rows = index.IsUnique && index.OrderedKeys.Count == 1 ? Math.Min(1, matches) : matches;
            var lookup = !dependency.CandidateIndexes.Contains(index.Name);
            if (JoinEstimator.SeekPages(index, target.Total, rows, lookup, clustered) is not double pages) continue;
            if (pages < best.Item3) best = (index.Name, lookup ? "Seek + lookup" : "Seek", pages);
        }
        return best;
    }

    private static string Describe(IndexCost cost) =>
        cost.Access + (cost.Lookup ? " + lookup" : "");
}
