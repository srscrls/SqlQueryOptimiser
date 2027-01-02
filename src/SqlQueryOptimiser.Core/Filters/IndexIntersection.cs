namespace SqlQueryOptimiser.Core.Analysis;

public sealed record IndexIntersection(IReadOnlyList<IndexCost> Branches, long MatchingRows);
