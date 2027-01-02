using System.Globalization;

namespace SqlQueryOptimiser.Core.Analysis;

/// <summary>Rebind one parameter against a fixed catalog snapshot. Only physical choices define a plan variant.</summary>
public sealed class ParameterSensitivityAnalyser(IDependencyAnalyser analyser, IIndexScenarioOptimiser optimiser)
{
    private static readonly CultureInfo Culture = CultureInfo.InvariantCulture;
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
    private sealed record Sample(object Value, string Source);

    public SensitivityReport Compare(DependencyAnalysis analysis, ParameterTarget target, string extraValues,
        CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var query = analysis.Query;
        if (analysis.Diagnostics.Concat(query.Diagnostics).Any(d => d.Severity != DiagnosticSeverity.Information))
            return new([], "Resolve analysis warnings before comparing plans.");
        if (!ParameterTarget.Find(analysis).Contains(target))
            return new([], "Analyse this parameter again.");
        if (query.Blocks.HasBoundaries && query.Blocks.AggregatePlan == null)
            return new([], "This nested query does not yet have a comparable join plan.");
        var index = Histogram(query.ResolvedObjects[target.Reference], target.Column);
        var current = query.Parameters.Values.FirstOrDefault(p => Names.Equals(p.Key, target.Name)).Value;
        var baseline = optimiser.Evaluate(analysis, []);
        if (baseline.Plan.Steps.Count == 0) return new([], baseline.Plan.Summary);

        var variants = new List<JoinPlan> { baseline.Plan };
        var cases = new List<SensitivityCase>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var baselineValue = Value(current);
        seen.Add(baselineValue);
        cases.Add(CreateCase(baseline, baselineValue, current is null or DBNull ? "Unknown estimate" : "Current", 1, "Baseline"));
        var candidates = Candidates(analysis, target, index, extraValues).Where(s => seen.Add(Value(s.Value))).ToList();
        const int limit = 512;
        foreach (var sample in candidates.Take(limit))
        {
            token.ThrowIfCancellationRequested();
            var parameters = query.Parameters.WithValue(target.Name, sample.Value);
            var rebound = analyser.Analyse(query with { Parameters = parameters, Blocks = query.Blocks with { AggregatePlan = null } });
            var scenario = optimiser.Evaluate(rebound, []);
            var plan = scenario.Plan;
            var variant = 0;
            if (plan.Steps.Count > 0 && !rebound.Diagnostics.Any(d => d.Severity != DiagnosticSeverity.Information))
            {
                variant = variants.FindIndex(p => Changes(p, plan).Count == 0) + 1;
                if (variant == 0)
                {
                    variants.Add(plan);
                    variant = variants.Count;
                }
            }
            var change = variant switch
            {
                0 => "No plan",
                1 => "Same plan",
                _ => string.Join(", ", Changes(baseline.Plan, plan))
            };
            cases.Add(CreateCase(scenario, Value(sample.Value), sample.Source, variant, change));
        }
        var summary = $"{target.Name} · {cases.Count - 1} alternatives · {variants.Count} plan{(variants.Count == 1 ? "" : "s")} · {cases.Count(c => c.Changed)} changes from P1.";
        if (index == null) summary += " No leading-key histogram. Estimates may use average density.";
        else
        {
            summary += $" {index.Name}";
            if (index.Statistics?.SamplePercent is double percent) summary += $" ({percent:N1}% sampled)";
            summary += ".";
        }
        if (candidates.Count > limit) summary += $" Showing the first {limit} alternatives.";
        if (current is null or DBNull) summary += " Baseline uses an unknown value, not an observed NULL count.";
        return new(cases, summary);

        SensitivityCase CreateCase(IndexScenario scenario, string value, string source, int variant, string change)
        {
            var filter = scenario.Costs.GetValueOrDefault(target.Reference)?.OutputRows;
            if (filter == null && scenario.Plan.AggregateSql != null && scenario.Plan.Steps[0].Reference == target.Reference)
                filter = BlockEstimates.Ceiling(scenario.Plan.Steps[0].OutputRows);
            double? frequency = null;
            if (index != null && source != "Unknown estimate")
                frequency = HistogramEstimator.EqualityFrequency(index, value);
            return new(value, source, filter, frequency, scenario.Plan, variant, change)
            { Skew = index?.AverageRowsPerLeadingValue > 0 ? frequency / index.AverageRowsPerLeadingValue : null };
        }
    }

    private static IReadOnlyList<string> Changes(JoinPlan baseline, JoinPlan candidate)
    {
        var changes = new List<string>();
        if (!baseline.Steps.Select(s => s.Reference).SequenceEqual(candidate.Steps.Select(s => s.Reference)))
            changes.Add("Join order");
        var left = baseline.Steps.OrderBy(s => s.Reference.Value).ToArray();
        var right = candidate.Steps.OrderBy(s => s.Reference.Value).ToArray();
        if (!left.Select(s => s.Index).SequenceEqual(right.Select(s => s.Index))) changes.Add("Index");
        if (!left.Select(s => s.Access).SequenceEqual(right.Select(s => s.Access))) changes.Add("Access");
        if (!baseline.Steps.Select(s => s.Algorithm).SequenceEqual(candidate.Steps.Select(s => s.Algorithm))) changes.Add("Join method");
        var a = baseline.Ordering.FirstOrDefault();
        var b = candidate.Ordering.FirstOrDefault();
        if (a?.Aggregation != b?.Aggregation) changes.Add("Aggregate");
        if (a?.Sort != b?.Sort || a?.Direction != b?.Direction) changes.Add("Ordering");
        return changes;
    }

    private static IndexMetadata? Histogram(ObjectMetadata table, string column) =>
        table.Indexes.Where(i => !i.IsDisabled && i.FilterPredicate == null && i.Histogram.Count > 0 &&
            Names.Equals(i.OrderedKeys.FirstOrDefault()?.Column, column))
            .OrderByDescending(i => i.Statistics?.Sampled).ThenByDescending(i => i.Histogram.Count).FirstOrDefault();

    private static string Value(object? value) => value switch
    {
        null => "Unspecified",
        DBNull => "NULL",
        DateTime dt => dt.ToString("yyyy-MM-dd HH:mm:ss.FFFFFFF", Culture),
        _ => Convert.ToString(value, Culture)!
    };

    private static IEnumerable<Sample> Candidates(DependencyAnalysis analysis, ParameterTarget target,
        IndexMetadata? index, string extraValues)
    {
        foreach (var line in extraValues.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var value = QueryParameters.Parse("@test=" + line).Values.Single().Value;
            if (value == DBNull.Value) throw new FormatException("Use a non-null comparison value. NULL has no histogram equality estimate.");
            yield return new(value, "Entered");
        }
        if (index != null)
            foreach (var sample in Steps(index, "Histogram")) yield return sample;

        // Values may be rare on the filtered key but frequent on its joined counterpart.
        foreach (var join in analysis.Conditions.Where(c => c.Join == JoinKind.Inner && c.Source == target.Reference &&
            c.SourceColumns is [var key] && Names.Equals(key, target.Column) && c.Predicates.Count == 1))
        {
            var table = analysis.Query.ResolvedObjects[join.Target];
            if (Histogram(table, join.Predicates[0].Column) is { } other)
                foreach (var sample in Steps(other, table.Name.Name)) yield return sample;
        }
    }

    private static IEnumerable<Sample> Steps(IndexMetadata index, string origin)
    {
        foreach (var step in index.Histogram)
            if (step.High is int or long or byte or short or decimal or double or float or string or DateTime)
                yield return new(step.High is DateTime date ? Value(date) : step.High, origin);

        // One representative interior integer for populated histogram ranges.
        decimal? low = null;
        foreach (var step in index.Histogram)
        {
            if (step.High is not (byte or short or int or long)) continue;
            var high = Convert.ToDecimal(step.High, Culture);
            if (low != null && high - low > 1 && step.Range > 0)
                yield return new((long)Math.Floor((high + low.Value) / 2), "Range sample");
            low = high;
        }
    }
}
