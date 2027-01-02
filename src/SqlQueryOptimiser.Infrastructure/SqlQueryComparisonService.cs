using System.Data;
using Microsoft.Data.SqlClient;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SqlQueryOptimiser.Core;
using SqlQueryOptimiser.Core.Analysis;

namespace SqlQueryOptimiser.Infrastructure;

public sealed class SqlQueryComparisonService : IQueryComparisonService
{
    public async Task<QueryComparison> CompareAsync(ServerConnection server, string database,
        string original, string optimised, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var inputs = QueryInputs.Read(original, server.Parameters);
        Validate(inputs.Sql);
        Validate(optimised);
        await using var connection = (SqlConnection)await SqlDatabaseBrowser.Factory(server, database, pooling: false)
            .OpenAsync(token).ConfigureAwait(false);
        using var setup = connection.CreateCommand();
        setup.CommandText = "SET STATISTICS IO ON; SET STATISTICS TIME ON;";
        await setup.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        var first = await Measure(connection, inputs.Sql, "Original", inputs.Parameters, token).ConfigureAwait(false);
        var second = await Measure(connection, optimised, "Optimised", inputs.Parameters, token).ConfigureAwait(false);
        return new(first, second);
    }

    // Validate both batches before submitting either one. Reject sequence increments even in a SELECT.
    private static void Validate(string sql)
    {
        using var reader = new StringReader(sql);
        var script = new TSql170Parser(true).Parse(reader, out var errors);
        if (errors.Count != 0 || script is not TSqlScript
            { Batches: [{ Statements: [SelectStatement { Into: null }] }] } ||
            script.ScriptTokenStream.Any(t => t.TokenType == TSqlTokenType.Go))
            throw new InvalidOperationException("Comparison requires a single SELECT without INTO or batch separators.");
        script.Accept(new SequenceGuard());
    }

    private sealed class SequenceGuard : TSqlFragmentVisitor
    {
        public override void ExplicitVisit(NextValueForExpression node) =>
            throw new InvalidOperationException("Comparison cannot run NEXT VALUE FOR.");
    }

    private static async Task<QueryMeasurement> Measure(SqlConnection connection, string sql, string label, QueryParameters parameters,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var stats = new ExecutionStatistics();
        void Capture(object sender, SqlInfoMessageEventArgs args)
        {
            foreach (SqlError error in args.Errors) stats.Record(error.Number, error.Message);
        }

        connection.InfoMessage += Capture;
        try
        {
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            foreach (var (name, value) in parameters.Values)
            {
                if (value == DBNull.Value) command.Parameters.Add(name, SqlDbType.Int).Value = DBNull.Value;
                else command.Parameters.AddWithValue(name, value);
            }
            command.CommandTimeout = 120;
            long rows = 0;
            await using (var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, token)
                .ConfigureAwait(false))
            {
                // Drain the complete response, including statistics sent after the result set.
                do
                {
                    while (await reader.ReadAsync(token).ConfigureAwait(false)) rows++;
                } while (await reader.NextResultAsync(token).ConfigureAwait(false));
            }
            token.ThrowIfCancellationRequested();
            return stats.Finish(rows);
        }
        catch (Exception ex) when (ex is SqlException or InvalidOperationException)
        {
            token.ThrowIfCancellationRequested();
            throw new InvalidOperationException($"{label} query failed. {ex.Message}", ex);
        }
        finally { connection.InfoMessage -= Capture; }
    }
}
