namespace SqlQueryOptimiser.Core.Analysis;

public enum AccessMethod { TableScan, IndexScan, IndexSeek, KeyLookup, RidLookup, Other }
public enum JoinAlgorithm { NestedLoops, HashMatch, Merge, Adaptive, Other }

public sealed record ObjectAccess(ReferenceId Reference, AccessMethod Method, string? IndexName);

/// <summary>Ordered inputs preserve join order and nesting. Keep other SQL Server operators by name.</summary>
public sealed record PlanOperator(
    string LogicalOperation,
    string PhysicalOperation,
    double? EstimatedRows,
    long? ActualRows,
    IReadOnlyList<PlanOperator> Inputs,
    ObjectAccess? Access = null,
    JoinAlgorithm? Join = null);

public sealed record ExecutionPlan(PlanOperator Root, double? EstimatedSubtreeCost);

/// <summary>A proposal for evaluation. Equivalence and performance are unverified.</summary>
public sealed record RewriteCandidate(string Sql, string Rationale, ExecutionPlan? EstimatedPlan);

public sealed record AnalysisRequest
{
    public string Sql { get; }
    public ProfilingPolicy Profiling { get; }

    public AnalysisRequest(string sql, ProfilingPolicy? profiling = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sql);
        Sql = sql;
        Profiling = profiling ?? ProfilingPolicy.EstimatesOnly;
    }
}

/// <summary>Unavailable stages remain null. Diagnostics aggregate all attempted stages.</summary>
public sealed record AnalysisResult(
    DependencyAnalysis? Dependencies,
    CardinalityAnalysis? Cardinality,
    ExecutionPlan? OriginalPlan,
    IReadOnlyList<RewriteCandidate> Candidates,
    IReadOnlyList<Diagnostic> Diagnostics);
