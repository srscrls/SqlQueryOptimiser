namespace SqlQueryOptimiser.Core.Analysis;

public sealed record JoinCalculation(double SourceRows, double TargetRows, double Selectivity, bool Outer,
    double? RowsPerProbe, string? Literal, string? ParameterName = null);

public sealed record JoinStep(int Number, ReferenceId Reference, string Table, string Algorithm, string Index, string Access,
    double OutputRows, double Pages, double? LoopPages = null, double? HashPages = null, string? Condition = null)
{
    public string? Scope { get; init; }
    public bool IsAggregate { get; init; }
    public JoinCalculation? Calculation { get; init; }
    public IndexCost? Path { get; init; }
    public AccessCondition? ProbeCondition { get; init; }
    public HashBuild? Build { get; init; }
    public double RowsRead { get; init; }
    public IndexUnion? Union { get; init; }
    public IndexIntersection? Intersection { get; init; }
    public IReadOnlyList<IndexCost> Branches => Intersection?.Branches ?? Union?.Branches ?? [];
}

public sealed record JoinPlan(string Summary, IReadOnlyList<JoinStep> Steps)
{
    public string? AggregateSql { get; init; }
    public double Pages => Steps.Sum(s => s.Pages);
    public double RowsRead => Steps.Sum(s => s.RowsRead);
    public double PeakHashKiB => Steps.Select(s => s.Build?.KiB ?? 0).DefaultIfEmpty().Max();
}

/// <summary>Minimum logical reads for connected left-deep plans on a tree of equality joins.</summary>
public static class JoinPlanner
{
    private sealed record Input(int Bit, ReferenceId Reference, string Label, double Rows, double Total, IndexCost Access);
    private sealed record ProbeCost(string Index, string Access, double Pages, double Rows, SeekBound? Bound = null);
    private sealed record Edge(Input From, Input To, double Selectivity, ProbeCost Probe, AccessCondition Condition)
    {
        public bool Outer => Condition.Join != JoinKind.Inner;
    }
    private sealed record State(double Rows, double Pages, JoinStep[] Steps, double PeakBytes, double Work);

    public static JoinPlan Plan(DependencyAnalysis analysis, IReadOnlyDictionary<ReferenceId, FilterEstimate> costs)
    {
        if (analysis.Query.Blocks.AggregatePlan is { } aggregate) return aggregate;
        if (analysis.Query.Blocks.HasBoundaries)
            return new("Separate query scopes remain. See Query blocks for estimates and rewrite details.", []);
        var joins = analysis.Conditions.Where(c => c.Join != null).ToArray();
        var tables = analysis.Query.UnderlyingTables.ToArray();
        if (joins.Length == 0 && (tables.Length != 1 || !(analysis.Conditions.Any(c => c.Alternatives.Count > 0 || c.Predicates.Any(p => p.Bound?.ParameterName != null))
            || analysis.Query.ResolvedObjects.Values.Any(t => t.Indexes.Any(i => i.Eligible && i.FilterPredicate != null))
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
            edges.Add(new(from, to, selectivity.Value, probe, join));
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
                { Path = input.Access, Union = input.Access.Union, Intersection = input.Access.Intersection, RowsRead = input.Access.RowsRead ?? input.Total }],
                0, input.Access.RowsRead ?? input.Total);
        }

        // The same joined subset has the same cardinality in every order under independence.
        for (var mask = 1; mask < states.Length; mask++)
        {
            if (states[mask] is not { } current) continue;
            HashBuild? build = null;
            foreach (var edge in edges)
            {
                if ((mask & edge.From.Bit) == 0 || (mask & edge.To.Bit) != 0) continue;
                var next = mask | edge.To.Bit;
                var loops = current.Rows * edge.Probe.Pages;
                var hash = (double)edge.To.Access.Pages!.Value;
                var useLoops = loops <= hash;
                var pages = Math.Min(loops, hash);
                var total = current.Pages + pages;
                var prior = states[next];
                if (prior != null && prior.Pages < total) continue;
                if (!useLoops)
                    build ??= new(current.Rows, HashBuild.Width(analysis, current.Steps.Select(s => s.Reference).ToHashSet()));
                var hashBuild = useLoops ? null : build;
                var peak = Math.Max(current.PeakBytes, hashBuild?.Bytes ?? 0);
                var read = useLoops ? current.Rows * edge.Probe.Rows : edge.To.Access.RowsRead ?? edge.To.Total;
                var work = current.Work + read + current.Rows;
                if (prior != null && prior.Pages == total &&
                    (prior.PeakBytes < peak || prior.PeakBytes == peak && prior.Work <= work)) continue;
                var output = current.Rows * edge.To.Rows * edge.Selectivity;
                if (edge.Outer) output = Math.Max(current.Rows, output);
                var filterPath = useLoops && edge.Probe.Pages < hash ? null : edge.To.Access;
                var step = new JoinStep(current.Steps.Length + 1, edge.To.Reference, edge.To.Label,
                    useLoops ? "Nested loops" : "Hash join",
                    useLoops ? edge.Probe.Index : edge.To.Access.Index,
                    useLoops ? edge.Probe.Access : Describe(edge.To.Access), output, pages, loops, hash, edge.Condition.Sql)
                {
                    Calculation = new(current.Rows, edge.To.Rows, edge.Selectivity, edge.Outer,
                        useLoops ? edge.Probe.Rows : null, useLoops ? edge.Probe.Bound?.Literal : null,
                        useLoops ? edge.Probe.Bound?.ParameterName : null),
                    Path = filterPath, ProbeCondition = filterPath == null ? edge.Condition : null,
                    RowsRead = read, Build = hashBuild,
                    Union = filterPath?.Union, Intersection = filterPath?.Intersection
                };
                states[next] = new(output, total, [.. current.Steps, step], peak, work);
            }
        }

        if (states[^1] is not { } best) return new("No connected join order found.", []);
        var note = fallback.Count == 0 ? "" : $"  •  Unfiltered fallback for {string.Join(", ", fallback)}";
        var plan = new JoinPlan("", best.Steps);
        return plan with
        {
            Summary = $"Estimated logical pages  {best.Pages:N2}   •   Rows read  {plan.RowsRead:N0}   •   " +
                $"Peak hash estimate  {plan.PeakHashKiB:N2} KiB   •   Output  {best.Rows:N2} rows{note}"
        };
    }

    private static double? Selectivity(DependencyAnalysis analysis, AccessCondition join, Input from, Input to)
    {
        if (from.Total == 0 || to.Total == 0) return 0;
        if (join.Predicates.Count == 1)
        {
            var sourceKey = join.SourceColumns![0];
            var targetKey = join.Predicates[0].Column;
            var left = EqualityBound(analysis, join.Source!.Value, sourceKey)?.EstimateValue;
            var right = EqualityBound(analysis, join.Target, targetKey)?.EstimateValue;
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

    private static SeekBound? EqualityBound(DependencyAnalysis analysis, ReferenceId id, string column) =>
        analysis.Conditions.Where(c => c.Target == id && c.Join == null)
            .SelectMany(c => c.Predicates)
            .FirstOrDefault(p => p.Column == column && p.Bound is { Kind: BoundKind.Equal, EstimateValue: not null })
            ?.Bound;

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

    private static ProbeCost Probe(DependencyAnalysis analysis,
        AccessCondition join, Input target)
    {
        var table = analysis.Query.ResolvedObjects[join.Target];
        var dependency = analysis.Dependencies.First(d => d.Reference == join.Target);
        var clustered = table.Indexes.FirstOrDefault(i => i.TypeDescription == "CLUSTERED" && !i.IsDisabled);
        var best = new ProbeCost(target.Access.Index, Describe(target.Access), (double)target.Access.Pages!.Value, target.Access.RowsRead ?? target.Total);
        foreach (var index in table.Indexes.OrderBy(i => i.LeafPages))
        {
            if (!join.Seeks.TryGetValue(index.Name, out var seek) || seek.Potential != SeekPotential.Conditional ||
                index.Depth is not > 0 || index.LeafPages is not > 0 || target.Total <= 0 ||
                JoinEstimator.RowsRead(index, join) is not double rows) continue;
            SeekBound? sourceBound = null;
            if (join.Predicates.Count == 1 &&
                EqualityBound(analysis, join.Source!.Value, join.SourceColumns![0]) is { EstimateValue: string value } bound &&
                HistogramEstimator.EqualityFrequency(index, value) is double matches)
            {
                sourceBound = bound;
                rows = index.IsUnique && index.OrderedKeys.Count == 1 ? Math.Min(1, matches) : matches;
            }
            var lookup = !dependency.CandidateIndexes.Contains(index.Name);
            if (JoinEstimator.SeekPages(index, target.Total, rows, lookup, clustered) is not double pages) continue;
            if (pages < best.Pages) best = new(index.Name, lookup ? "Seek + lookup" : "Seek", pages, rows, sourceBound);
        }
        return best;
    }

    private static string Describe(IndexCost cost) =>
        cost.Access + (cost.Lookup ? " + lookup" : "");
}
