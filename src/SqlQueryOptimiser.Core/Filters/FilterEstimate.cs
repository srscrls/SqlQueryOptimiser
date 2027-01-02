namespace SqlQueryOptimiser.Core.Analysis;

public sealed record FilterEstimate(long? TableRows, long? OutputRows, IReadOnlyList<IndexCost> Paths)
{
    public IReadOnlyDictionary<string, long?> PredicateRows { get; init; } = new Dictionary<string, long?>();
    public bool HasSeekPair { get; init; }
}
