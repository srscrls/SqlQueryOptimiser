namespace SqlQueryOptimiser.Core.Analysis;

/// <summary>A proposal for evaluation. Equivalence and performance are unverified.</summary>
public sealed record RewriteCandidate(string Sql, string Rationale, ExecutionPlan? EstimatedPlan);
