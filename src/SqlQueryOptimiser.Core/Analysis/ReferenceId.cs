namespace SqlQueryOptimiser.Core.Analysis;

/// <summary>Unique per occurrence within an analysis, including self-joins and nested scopes.</summary>
public readonly record struct ReferenceId(int Value);
