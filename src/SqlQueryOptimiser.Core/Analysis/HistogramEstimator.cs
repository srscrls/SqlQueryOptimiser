using System.Globalization;

namespace SqlQueryOptimiser.Core.Analysis;

public sealed record HistogramStep(object? High, double Equal, double Range, double Distinct, double Average);
public enum BoundKind { Equal, Less, LessEqual, Greater, GreaterEqual }
public sealed record SeekBound(BoundKind Kind, string? Literal)
{
    public string? ParameterName { get; init; }
    public string? ParameterValue { get; init; }
    public string? EstimateValue => Literal ?? ParameterValue;
}

internal static class HistogramEstimator
{
    private readonly record struct Position(double Below, double Equal, HistogramStep? Step = null, bool Boundary = false);

    internal static IReadOnlyList<HistogramStep> MatchingSteps(IndexMetadata index, ColumnPredicate[] predicates)
    {
        var steps = index.Histogram.Where(h => h.High != null).ToArray();
        return predicates.SelectMany(p => p.Values ?? [p.Bound?.EstimateValue])
            .OfType<string>().Select(value => Locate(steps, value)?.Step).OfType<HistogramStep>().Distinct().ToArray();
    }

    internal static double? EqualityFrequency(IndexMetadata index, string literal) =>
        Locate(index.Histogram.Where(h => h.High != null).ToArray(), literal)?.Equal;

    internal static double[]? EstimatePoints(IndexMetadata index, IReadOnlyList<string?> values)
    {
        var unique = index.IsUnique && index.OrderedKeys.Count == 1;
        var steps = index.Histogram.Where(h => h.High != null).ToArray();
        var rows = new double[values.Count];
        for (var i = 0; i < values.Count; i++)
        {
            var hit = values[i] is string literal ? Locate(steps, literal)?.Equal : null;
            var frequency = unique ? Math.Min(hit ?? 1, 1) : hit ?? index.AverageRowsPerLeadingValue;
            if (frequency is not >= 0) return null;
            rows[i] = frequency.Value;
        }
        return rows;
    }

    public static (long Rows, string Detail)? Estimate(IndexMetadata index, ColumnPredicate[] predicates, bool point)
    {
        var steps = index.Histogram.Where(s => s.High != null).ToArray();
        var total = steps.Sum(s => s.Range + s.Equal);
        var average = index.AverageRowsPerLeadingValue;
        (long, string)? Result(double rows, string source) =>
            rows is >= 0 and < long.MaxValue
                ? (Math.Min(index.ApproximateRows ?? long.MaxValue,
                    (long)Math.Round(rows, MidpointRounding.AwayFromZero)), source)
                : null;

        if (point)
        {
            var value = predicates.FirstOrDefault(p => p.Bound is { Kind: BoundKind.Equal, EstimateValue: not null })?.Bound?.EstimateValue;
            if (value != null && Locate(steps, value) is { } hit)
                return Result(hit.Equal, hit.Step == null ? "Outside the histogram bounds."
                    : hit.Boundary ? $"Histogram boundary {value} uses EQ_ROWS = {hit.Equal:N3}."
                    : $"Inside the step ending at {hit.Step.High}, min(RANGE_ROWS, AVG_RANGE_ROWS) = {hit.Equal:N3}.");
            return average is > 0 ? Result(Math.Max(1, average.Value), "Average frequency across distinct leading-key values.") : null;
        }

        if (total <= 0 || predicates.Any(p => p.Kind == PredicateKind.InList)) return null;
        double lower = 0, upper = total;
        var ranges = predicates.Where(p => p.Kind == PredicateKind.Range).ToArray();
        if (ranges.Length == 0) return null;
        var parameters = new List<BoundKind>();
        foreach (var predicate in ranges)
        {
            if (predicate.Bound is not { } bound) return null;
            if (bound.EstimateValue == null)
            {
                parameters.Add(bound.Kind);
                continue;
            }
            if (Locate(steps, bound.EstimateValue) is not { } position) return null;
            var through = position.Below + position.Equal;
            switch (bound.Kind)
            {
                case BoundKind.Less: upper = Math.Min(upper, position.Below); break;
                case BoundKind.LessEqual: upper = Math.Min(upper, through); break;
                case BoundKind.Greater: lower = Math.Max(lower, through); break;
                case BoundKind.GreaterEqual: lower = Math.Max(lower, position.Below); break;
            }
        }
        if (parameters.Count > 0)
        {
            if (average is not > 0) return null;
            var available = Math.Max(0, upper - lower);
            var frequency = Math.Min(average.Value, available);
            if (available == 0) return Result(0, "No rows within the literal bounds.");
            if (parameters.Count == 1)
            {
                var inclusive = parameters[0] is BoundKind.LessEqual or BoundKind.GreaterEqual;
                return Result((available + (inclusive ? frequency : -frequency)) / 2,
                    "Unknown cutoff. Assumes a midpoint within the remaining range and average key frequency.");
            }
            if (parameters.Count != 2 || parameters.Count(k => k is BoundKind.Less or BoundKind.LessEqual) != 1)
                return null;

            // Mean distance between two uniformly drawn ranks from 1..n, sorted into bounds.
            var n = available / frequency;
            var distance = (n - 1 / n) / 3;
            var excluded = parameters.Count(k => k is BoundKind.Less or BoundKind.Greater);
            var width = distance + 1 - excluded + (excluded == 2 ? 1 / n : 0);
            return Result(Math.Max(0, width * frequency),
                "Unknown bounds. Uses average interval width for two ordered cutoffs and average key frequency.");
        }
        return Result(Math.Max(0, upper - lower), $"Leading-key histogram range. Upper cumulative {upper:N3} − lower {lower:N3}. Partial steps assume uniform distribution.");
    }

    private static double Distance(decimal high, decimal low) =>
        low < 0 && high > 0 ? (double)high - (double)low : (double)(high - low);

    private static Position? Locate(HistogramStep[] steps, string literal)
    {
        if (steps.Length == 0) return null;
        double prior = 0;
        // SQL collation can differ from local ordering. Only compare exact text boundaries.
        if (steps[0].High is string)
        {
            foreach (var step in steps)
            {
                if (step.High as string == literal) return new(prior + step.Range, step.Equal, step, true);
                prior += step.Range + step.Equal;
            }
            return null;
        }

        var culture = CultureInfo.InvariantCulture;
        decimal value;
        if (steps[0].High is DateTime)
        {
            if (!DateTime.TryParseExact(literal, ["yyyyMMdd", "yyyy-MM-dd", "yyyy-MM-ddTHH:mm:ss.FFFFFFF",
                "yyyy-MM-dd HH:mm:ss.FFFFFFF"], culture, DateTimeStyles.None, out var date)) return null;
            value = date.Ticks;
        }
        else if (!decimal.TryParse(literal, NumberStyles.Float, culture, out value)) return null;

        decimal? previous = null;
        foreach (var step in steps)
        {
            decimal high;
            if (step.High is DateTime time) high = time.Ticks;
            else if (step.High is byte or short or int or long or decimal or float or double)
            {
                if (!decimal.TryParse(Convert.ToString(step.High, culture), NumberStyles.Float, culture, out high))
                    return null;
            }
            else return null;

            if (value == high) return new(prior + step.Range, step.Equal, step, true);
            if (value < high)
            {
                if (previous is not decimal low) return new(0, 0);
                var equal = Math.Min(step.Range, step.Average);
                // Centre the estimated equality mass at the cutoff within the open interval.
                var span = Distance(high, low);
                var offset = Distance(value, low);
                var below = step.High is byte or short or int or long && span > 1 && decimal.IsInteger(value)
                    ? step.Range * (offset - 1) / (span - 1)
                    : step.Range * (offset / span) - equal / 2;
                below = Math.Clamp(below, 0, step.Range - equal);
                return new(prior + below, equal, step);
            }
            previous = high;
            prior += step.Range + step.Equal;
        }
        return new(prior, 0);
    }
}
