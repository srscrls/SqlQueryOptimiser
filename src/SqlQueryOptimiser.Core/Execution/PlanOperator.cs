namespace SqlQueryOptimiser.Core.Analysis;

/// <summary>Ordered inputs preserve join order and nesting. Keep other SQL Server operators by name.</summary>
public sealed record PlanOperator(
    string LogicalOperation,
    string PhysicalOperation,
    double? EstimatedRows,
    long? ActualRows,
    IReadOnlyList<PlanOperator> Inputs,
    ObjectAccess? Access = null,
    JoinAlgorithm? Join = null);
