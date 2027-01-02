namespace SqlQueryOptimiser.Core.Analysis;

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
