namespace SqlQueryOptimiser.Core.Analysis;

public enum SeekPotential { Yes, No, Conditional, Unknown }

public sealed record SeekAssessment(SeekPotential Potential, string Reason)
{
    public string? EstimateDetail { get; init; }
    public bool UniquePoint { get; init; }
    public long? EstimatedRows { get; init; }
    public IReadOnlyDictionary<string, SeekPotential> KeyPotential { get; init; }
        = new Dictionary<string, SeekPotential>();

    public SeekPotential ForColumn(string column) =>
        KeyPotential.GetValueOrDefault(column, Potential == SeekPotential.Unknown
            ? SeekPotential.Unknown : SeekPotential.No);
}

public enum PredicateKind { Equality, InList, Range, Join, NonSargable, Unknown }

public sealed record ColumnPredicate(string Column, PredicateKind Kind, string Detail, SeekBound? Bound = null);

public interface IIndexAnalyser
{
    SeekAssessment Assess(IndexMetadata index, IReadOnlyList<RequiredColumn> columns,
        IReadOnlyList<ColumnPredicate> predicates, bool complete);
}

/// <summary>Static rowstore key analysis. Estimates eligibility, not the optimiser's chosen access path.</summary>
public sealed class IndexAnalyser : IIndexAnalyser
{
    public SeekAssessment Assess(IndexMetadata index, IReadOnlyList<RequiredColumn> columns,
        IReadOnlyList<ColumnPredicate> predicates, bool complete)
    {
        if (index.IsDisabled) return new(SeekPotential.No, "Index is disabled.");
        if (!complete) return new(SeekPotential.Unknown, "Column binding or expansion is incomplete.");
        if (index.TypeDescription is not ("CLUSTERED" or "NONCLUSTERED") || index.OrderedKeys.Count == 0)
            return new(SeekPotential.Unknown, "No supported rowstore key.");
        if (index.FilterPredicate != null)
            return new(SeekPotential.Unknown, "Query must imply the index filter.");

        var prefix = new List<string>();
        var keys = new Dictionary<string, SeekPotential>();
        var conditional = false;
        var pointKeys = 0;
        foreach (var key in index.OrderedKeys)
        {
            var matches = predicates.Where(p => p.Column == key.Column).ToArray();
            var match = matches.FirstOrDefault(p => p.Kind == PredicateKind.Equality)
                ?? matches.FirstOrDefault(p => p.Kind == PredicateKind.InList)
                ?? matches.FirstOrDefault(p => p.Kind == PredicateKind.Range)
                ?? matches.FirstOrDefault(p => p.Kind == PredicateKind.Join);
            if (match == null)
            {
                var uncertain = matches.FirstOrDefault(p => p.Kind == PredicateKind.Unknown);
                var blocked = matches.FirstOrDefault(p => p.Kind == PredicateKind.NonSargable);
                var referenced = columns.Any(c => c.Name == key.Column &&
                    (c.Uses.Contains(ColumnUse.Filter) || c.Uses.Contains(ColumnUse.Join)));
                var reason = uncertain?.Detail ?? blocked?.Detail ??
                    (referenced ? "predicate shape is uncertain" : "no search predicate");
                if (prefix.Count == 0)
                {
                    var unknown = uncertain != null || (blocked == null && referenced);
                    var included = predicates.FirstOrDefault(p => index.IncludedColumns.Contains(p.Column));
                    var note = !unknown && included != null ? $" {included.Column} is included only." : "";
                    return new(unknown ? SeekPotential.Unknown : SeekPotential.No,
                        $"Leading key {key.Column}: {reason}.{note}");
                }
                if (uncertain != null || (blocked == null && referenced))
                    keys[key.Column] = SeekPotential.Unknown;
                prefix.Add($"Prefix stops at {key.Column}: {reason}");
                break;
            }

            if (match.Kind == PredicateKind.Equality && pointKeys == keys.Count) pointKeys++;
            prefix.Add($"{key.Column}: {match.Detail}");
            conditional |= match.Kind == PredicateKind.Join;
            keys[key.Column] = conditional ? SeekPotential.Conditional : SeekPotential.Yes;
            if (match.Kind == PredicateKind.Range)
            {
                if (prefix.Count < index.OrderedKeys.Count) prefix.Add("Range ends the seek prefix");
                break;
            }
        }

        if (conditional) prefix.Add("Depends on join order and algorithm");
        var uniquePoint = index.IsUnique && pointKeys == index.OrderedKeys.Count;
        var leading = predicates.Where(p => p.Column == index.OrderedKeys[0].Column).ToArray();
        var estimate = HistogramEstimator.Estimate(index, leading, pointKeys > 0);
        return new(keys[index.OrderedKeys[0].Column], string.Join(". ", prefix) + ".")
        {
            KeyPotential = keys,
            UniquePoint = uniquePoint,
            EstimateDetail = estimate?.Detail,
            EstimatedRows = index.ApproximateRows == 0 ? 0
                : uniquePoint ? 1
                : estimate?.Rows
        };
    }
}
