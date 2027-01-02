namespace SqlQueryOptimiser.Core.Analysis;

public sealed record IndexUnion(string Predicate, IReadOnlyList<IndexCost> Branches,
    IReadOnlyList<string> Keys, IReadOnlyList<string> Output, string? LookupIndex, long DistinctRows);
