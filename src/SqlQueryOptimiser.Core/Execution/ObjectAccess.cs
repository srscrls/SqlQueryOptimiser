namespace SqlQueryOptimiser.Core.Analysis;

public sealed record ObjectAccess(ReferenceId Reference, AccessMethod Method, string? IndexName);
