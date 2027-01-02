namespace SqlQueryOptimiser.Core.Analysis;

/// <summary>Rows produced by this occurrence after local predicates. Null means unavailable.</summary>
public sealed record RowCount(ReferenceId Reference, double? EstimatedRows, long? ObservedRows);
