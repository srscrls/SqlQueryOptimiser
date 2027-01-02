namespace SqlQueryOptimiser.Core.Analysis;

/// <summary>Compare ordering choices for the selected driver. Base page visits remain the primary cost.</summary>
internal static class OrderPlanner
{
    public static JoinPlan Apply(DependencyAnalysis analysis, OrderRequirement request, JoinPlan plan,
        IReadOnlyDictionary<ReferenceId, FilterEstimate> costs, string note)
    {
        var driver = plan.Steps[0];
        var table = analysis.Query.ResolvedObjects[driver.Reference];
        var source = analysis.Query.ResolvedObjects[request.Reference];
        var rows = plan.Steps[^1].OutputRows;
        var output = request.Grouped ? Groups(source, request, rows, plan.Steps.Count == 1) : rows;
        var width = 12d;
        foreach (var d in analysis.Dependencies)
        {
            var columns = analysis.Query.ResolvedObjects[d.Reference].Columns;
            foreach (var c in columns.Where(c => d.Columns.Any(k => k.Name == c.Name)))
                width += c.AverageBytes ?? Math.Max(1, IndexSizeEstimator.MaxBytes(c));
        }
        var alternatives = new List<(OrderAlternative Option, IndexCost Path)>();
        var preserved = driver.Reference == request.Reference && plan.Steps.Skip(1).All(s => s.Algorithm == "Nested loops");
        bool constantOrder = !request.ExpressionSort && request.Order.All(k => request.Fixed.Contains(k.Column));
        var sampled = source.Indexes.Where(i => i.OrderedKeys.Count > 0 && request.Groups.Contains(i.OrderedKeys[0].Column)
            && i.Statistics?.SamplePercent is < 100).Select(i => i.Statistics!.SamplePercent).Min();
        if (sampled != null) note += $" · Sampled group statistics ({sampled:N1}%). Distinct counts may be inaccurate.";
        var keys = string.Join(", ", request.SuggestedKeys().Select(k => k.Column + (k.Descending ? " DESC" : "")));
        foreach (var path in costs[driver.Reference].Paths.Where(p => p.Pages != null))
        {
            var index = table.Indexes.FirstOrDefault(i => i.Name == path.Index);
            var ordered = preserved && path.Branches.Count == 0 && path.Probes is null or 1 && index != null;
            var match = ordered ? request.Match(index!, table) : default;
            var reads = plan.Pages - driver.Pages + (double)path.Pages!.Value;
            var reason = !preserved ? "The join plan does not preserve the requested input order." :
                !ordered ? "Multiple probes or branches cannot guarantee order." :
                match.Direction != null ? "The index supplies the required sequence." :
                match.GroupedInput ? "Grouping keys are contiguous." : "The leading keys do not supply this order.";
            void Add(string aggregate, bool before, bool after, string? direction)
            {
                double? sorted = after && output == null ? null : (before ? rows : 0) + (after ? output : 0);
                double? hashRows = aggregate == "Hash" ? output : 0;
                var sort = before && after ? "Input + output" : before ? "Input" : after ? "Output" : "None";
                var memory = sorted == null || hashRows == null ? null : (double?)Math.Max(
                    Math.Max(before ? rows : 0, after ? output!.Value : 0) * width, hashRows.Value * (width + 16)) / 1024;
                var detail = (aggregate == "Hash" ? "Hash aggregation does not preserve input order." : reason) +
                    (keys.Length > 0 ? $" Candidate key order: {keys}." : "") +
                    (request.ExpressionSort ? " The ordering expression requires a separate sort." : "");
                alternatives.Add((new(path.Index, path.Access + (path.Lookup ? " + lookup" : ""), aggregate,
                    direction ?? "—", sort, reads, rows, output, sorted, memory, detail), path));
            }
            if (!request.Grouped)
                Add("—", false, !constantOrder && match.Direction == null, match.Direction);
            else
            {
                var needsOrder = !constantOrder;
                if (match.GroupedInput)
                    Add("Stream", false, needsOrder && match.Direction == null, match.Direction ?? "Forward");
                if (!match.GroupedInput || needsOrder && match.Direction == null && !request.ExpressionSort)
                    Add("Stream", true, needsOrder && request.ExpressionSort, null);
                Add("Hash", false, needsOrder, null);
            }
        }
        var ranked = alternatives.OrderBy(a => a.Option.Reads)
            .ThenBy(a => a.Option.Comparisons ?? double.MaxValue)
            .ThenBy(a => a.Option.MemoryKiB ?? double.MaxValue)
            .ThenBy(a => a.Option.Hash).ToArray();
        if (ranked.Length == 0) return plan;
        var (choice, selected) = ranked[0];
        var step = driver with
        {
            Index = selected.Index,
            Access = choice.Access,
            Path = selected,
            Union = selected.Union,
            Intersection = selected.Intersection,
            Pages = (double)selected.Pages!.Value,
            RowsRead = selected.RowsRead ?? driver.RowsRead
        };
        var estimate = output?.ToString("N1") ?? "unknown";
        var method = request.Grouped ? $" · {choice.Aggregation} aggregate" : "";
        return plan with
        {
            Steps = [step, .. plan.Steps.Skip(1)],
            Ordering = ranked.Select((a, i) => a.Option with { Choice = i == 0 ? "Selected" : "" }).ToArray(),
            Summary = $"{request.Purpose} · {choice.Reads:N1} estimated page reads{method} · Sort: {choice.Sort} · Output: {estimate} rows{note}"
        };
    }

    private static double? Groups(ObjectMetadata source, OrderRequirement request, double rows, bool single)
    {
        if (rows <= 1) return rows;
        var keys = request.Groups.Except(request.Fixed).ToArray();
        if (keys.Length == 0) return 1;
        if (single && source.Indexes.Any(i => i.IsUnique && !i.IsDisabled && i.FilterPredicate == null &&
            i.OrderedKeys.Count > 0 && i.OrderedKeys.All(k => keys.Contains(k.Column) || request.Fixed.Contains(k.Column)))) return rows;
        if (source.ApproximateTableRows is not > 0) return null;
        double domain = 1;
        foreach (var key in keys)
        {
            if (AggregateCost.Frequency(source, key) is not double frequency || frequency <= 0) return null;
            domain *= source.ApproximateTableRows.Value / frequency;
        }
        domain = Math.Clamp(domain, 1, source.ApproximateTableRows.Value);
        return rows >= source.ApproximateTableRows.Value ? domain : AggregateCost.Groups(rows, domain);
    }
}
