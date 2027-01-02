using System.Data;
using System.Data.Common;
using SqlQueryOptimiser.Core;
using SqlQueryOptimiser.Core.Analysis;

namespace SqlQueryOptimiser.Infrastructure;

public sealed class SqlCardinalityProfiler(IDbConnectionFactory factory) : ICardinalityProfiler
{
    public async Task<CardinalityAnalysis> ProfileAsync(DependencyAnalysis dependencies, ProfilingPolicy policy,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var report = await Task.Run(() => CardinalityProbes.Prepare(dependencies), cancellationToken).ConfigureAwait(false);
        if (policy.MaxRowsPerTable is not long limit || report.Stages.Count == 0) return report;
        var query = dependencies.Query;
        await using var connection = await factory.OpenAsync(cancellationToken).ConfigureAwait(false);
        var verified = new Dictionary<ObjectName, long>();
        foreach (var reference in query.UnderlyingTables)
        {
            var table = query.ResolvedObjects[reference.Id].Name;
            if (verified.ContainsKey(table)) continue;
            if (table.Database != null && !StringComparer.OrdinalIgnoreCase.Equals(table.Database, connection.Database))
                return Skip($"The resolved database for {table.Name} differs from the active database.");
            var stop = limit == long.MaxValue ? limit : limit + 1;
            var sql = $"SELECT COUNT_BIG(*) FROM (SELECT TOP ({stop}) 1 AS n FROM {CardinalityProbes.Table(table)}) AS checked_rows;";
            var size = await Count(connection, sql, QueryParameters.Empty, cancellationToken).ConfigureAwait(false);
            if (!policy.AllowsTable(size))
                return Skip($"{table.Schema}.{table.Name} exceeds the {limit:N0} row limit. No stage counts ran.");
            verified[table] = size;
        }

        var stages = new List<CardinalityStage>();
        var cache = new Dictionary<string, long>();
        foreach (var stage in report.Stages)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!cache.TryGetValue(stage.CountSql, out var rows))
            {
                rows = stage.Operation == "Table" && stage.Reference is { } id
                    ? verified[query.ResolvedObjects[id].Name]
                    : await Count(connection, stage.CountSql, query.Parameters, cancellationToken).ConfigureAwait(false);
                cache[stage.CountSql] = rows;
            }
            stages.Add(stage with { Actual = rows });
        }
        return CardinalityProbes.Report(stages);

        CardinalityAnalysis Skip(string message) => report with
        { Diagnostics = [new(DiagnosticSeverity.Warning, message)] };
    }

    private static async Task<long> Count(DbConnection connection, string sql, QueryParameters parameters, CancellationToken token)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.CommandTimeout = 120;
        foreach (var (name, value) in parameters.Values)
        {
            var parameter = command.CreateParameter();
            parameter.ParameterName = name;
            if (value == DBNull.Value) parameter.DbType = DbType.Int32;
            parameter.Value = value;
            command.Parameters.Add(parameter);
        }
        var result = await command.ExecuteScalarAsync(token).ConfigureAwait(false);
        return result is long count ? count : throw new InvalidOperationException("SQL Server returned no row count.");
    }
}
