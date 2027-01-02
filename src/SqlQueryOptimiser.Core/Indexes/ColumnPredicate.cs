namespace SqlQueryOptimiser.Core.Analysis;

public sealed record ColumnPredicate(string Column, PredicateKind Kind, string Detail, SeekBound? Bound = null)
{
    public IReadOnlyList<string?>? Values { get; init; }
}
