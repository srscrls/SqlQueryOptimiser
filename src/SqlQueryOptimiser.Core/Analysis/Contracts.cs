namespace SqlQueryOptimiser.Core.Analysis;

public sealed record SqlPreview(string Sql, string Message);

public interface IOptimisedSqlGenerator
{
    SqlPreview Generate(ExpandedQuery query, JoinPlan plan);
}

public interface IQueryAnalyser
{
    Task<AnalysisResult> AnalyseAsync(AnalysisRequest request, CancellationToken cancellationToken = default);
}

public interface IQueryParser
{
    ParseResult Parse(string sql);
}

/// <summary>Scoped to the selected SQL Server database. Return null for an unresolved name.</summary>
public interface IObjectCatalog
{
    Task<ObjectMetadata?> FindAsync(ObjectName name, CancellationToken cancellationToken = default);
}

/// <summary>Resolve recursively. Report cycles and opaque modules, preserving unresolved references.</summary>
public interface IQueryExpander
{
    Task<ExpandedQuery> ExpandAsync(ParsedQuery query, CancellationToken cancellationToken = default);
}

public interface IDependencyAnalyser
{
    DependencyAnalysis Analyse(ExpandedQuery query);
}

/// <summary>Obtain an estimated plan without executing the supplied statement.</summary>
public interface IEstimatedPlanProvider
{
    Task<ExecutionPlan?> GetPlanAsync(ParsedQuery query, CancellationToken cancellationToken = default);
}

/// <summary>
/// Never execute user SQL. Only issue read-only probes for fully resolved dependencies
/// when every underlying table passes the policy. Report skipped probes as diagnostics.
/// </summary>
public interface ICardinalityProfiler
{
    Task<CardinalityAnalysis> ProfileAsync(
        DependencyAnalysis dependencies,
        ProfilingPolicy policy,
        CancellationToken cancellationToken = default);
}

public interface IQueryOptimiser
{
    Task<IReadOnlyList<RewriteCandidate>> ProposeAsync(
        DependencyAnalysis dependencies,
        CardinalityAnalysis cardinality,
        ExecutionPlan? originalPlan,
        CancellationToken cancellationToken = default);
}
