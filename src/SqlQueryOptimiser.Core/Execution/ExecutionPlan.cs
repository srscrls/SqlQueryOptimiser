namespace SqlQueryOptimiser.Core.Analysis;

public sealed record ExecutionPlan(PlanOperator Root, double? EstimatedSubtreeCost);
