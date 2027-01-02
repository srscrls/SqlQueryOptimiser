using System.Data.Common;
using Microsoft.Data.SqlClient;
using SqlQueryOptimiser.Core;
using SqlQueryOptimiser.Core.Analysis;

namespace SqlQueryOptimiser.Infrastructure;

/// <summary>Optional sampling with session-local temporary indexes. Only aggregates leave the server.</summary>
internal sealed class SamplingObjectCatalog(IObjectCatalog catalog, IDbConnectionFactory connections) : IObjectCatalog, IIndexCompressionSampler, IFilteredIndexSampler
{
    public async Task<ObjectMetadata?> FindAsync(ObjectName name, CancellationToken cancellationToken = default)
    {
        var table = await catalog.FindAsync(name, cancellationToken);
        if (table is not { Kind: ObjectKind.Table, ApproximateTableRows: > 0, Name.Schema: not null }) return table;
        var target = Quote(table.Name.Schema) + "." + Quote(table.Name.Name);
        var columns = table.Columns.Where(c => c.VariableLength).ToArray();
        var samplePages = table.Indexes.Any(i => i.TypeDescription == "NONCLUSTERED" &&
            !i.IsDisabled && i.FilterPredicate == null && i.LeafPages >= 8);
        if (!samplePages && columns.Length == 0 && !table.Indexes.Any(i => i.TypeDescription == "NONCLUSTERED" &&
            i.Compression is IndexCompression.Page or IndexCompression.Row)) return table;

        await using var connection = await connections.OpenAsync(cancellationToken);
        if (columns.Length > 0)
        {
            try
            {
                table = await ReadWidths(connection, table, target, columns, cancellationToken);
            }
            catch (SqlException ex) when (OptionalSampleFailed(ex, cancellationToken)) { }
        }
        if (samplePages)
        {
            try
            {
                table = await ReadDensity(connection, table, target, cancellationToken);
            }
            catch (SqlException ex) when (OptionalSampleFailed(ex, cancellationToken)) { }
        }
        var indexes = table.Indexes.ToArray();
        for (var i = 0; i < indexes.Length; i++)
        {
            var index = indexes[i];
            if (index.Compression is not (IndexCompression.Row or IndexCompression.Page) ||
                index.TypeDescription != "NONCLUSTERED" || index.IsDisabled) continue;
            indexes[i] = index with { CompressionSample = await SqlCompressionSampler.ReadAsync(connection, table, index, cancellationToken) };
        }
        return table with { Indexes = indexes };
    }

    public async Task<long?> CountAsync(ObjectMetadata table, IReadOnlyList<LiteralFilter> terms, CancellationToken token)
    {
        const int limit = 8192;
        if (table.Name.Schema == null || table.ApproximateTableRows is not (> 0 and <= limit) ||
            terms.Count < 2 || terms.Any(t => t.Operator != "=" || !int.TryParse(t.SqlValue, out _) ||
                !table.Columns.Any(c => c.Name == t.Column && !c.IsComputed &&
                    c.SqlType is "bit" or "tinyint" or "smallint" or "int" or "bigint"))) return null;

        await using var connection = await connections.OpenAsync(token);
        await using var command = connection.CreateCommand();
        command.CommandTimeout = 5;
        var predicates = new List<string>();
        foreach (var term in terms)
        {
            var parameter = command.CreateParameter();
            parameter.ParameterName = $"@p{predicates.Count}";
            parameter.Value = int.Parse(term.SqlValue!, System.Globalization.CultureInfo.InvariantCulture);
            command.Parameters.Add(parameter);
            predicates.Add($"{Quote(term.Column)} = {parameter.ParameterName}");
        }
        var columns = string.Join(", ", terms.Select(t => Quote(t.Column)).Distinct());
        command.CommandText = $"""
            SELECT CASE WHEN COUNT_BIG(*) <= {limit}
                THEN COUNT_BIG(CASE WHEN {string.Join(" AND ", predicates)} THEN 1 END) END
            FROM (SELECT TOP ({limit + 1}) {columns} FROM {Quote(table.Name.Schema)}.{Quote(table.Name.Name)}) AS sample;
            """;
        try
        {
            return await command.ExecuteScalarAsync(token) as long?;
        }
        catch (SqlException error) when (OptionalSampleFailed(error, token)) { return null; }
    }

    public async Task<CompressionSample?> MeasureAsync(ObjectMetadata table, IndexMetadata index, CancellationToken token)
    {
        await using var connection = await connections.OpenAsync(token);
        return await SqlCompressionSampler.ReadAsync(connection, table, index, token);
    }

    private static bool OptionalSampleFailed(SqlException error, CancellationToken token) =>
        !token.IsCancellationRequested && error.Class < 20;

    private static string Quote(string name) => "[" + name.Replace("]", "]]") + "]";

    private static async Task<ObjectMetadata> ReadWidths(DbConnection connection, ObjectMetadata table,
        string target, ColumnMetadata[] columns, CancellationToken token)
    {
        var names = columns.Select(c => Quote(c.Name));
        var expressions = columns.Select(c =>
        {
            var length = $"DATALENGTH({Quote(c.Name)})";
            if (c.MaxBytes == -1) length = $"CASE WHEN {length} > 8000 THEN 24 ELSE {length} END";
            return $"AVG(CONVERT(float, COALESCE({length}, 0)))";
        });
        var sample = table.ApproximateTableRows > 8192 ? " TABLESAMPLE SYSTEM (8192 ROWS) REPEATABLE (42)" : "";
        await using var command = connection.CreateCommand();
        command.CommandTimeout = 5;
        command.CommandText = $"""
            SELECT {string.Join(", ", expressions)}
            FROM (SELECT TOP (8192) {string.Join(", ", names)} FROM {target}{sample}) AS sampled
            OPTION (MAXDOP 1);
            """;
        await using var reader = await command.ExecuteReaderAsync(token);
        if (!await reader.ReadAsync(token) || reader.IsDBNull(0)) return table;
        var measured = columns.Select((c, i) => c with { AverageBytes = reader.GetDouble(i) }).ToDictionary(c => c.Name);
        return table with { Columns = table.Columns.Select(c => measured.GetValueOrDefault(c.Name, c)).ToArray() };
    }

    private static async Task<ObjectMetadata> ReadDensity(DbConnection connection, ObjectMetadata table,
        string target, CancellationToken token)
    {
        await using var command = connection.CreateCommand();
        command.CommandTimeout = 5;
        command.CommandText = """
            DECLARE @id int = OBJECT_ID(@target, 'U');
            IF @id IS NOT NULL
            BEGIN
                SELECT i.name, SUM(p.avg_page_space_used_in_percent * p.page_count) / SUM(p.page_count) / 100.0
                FROM sys.indexes AS i
                CROSS APPLY sys.dm_db_index_physical_stats(DB_ID(), @id, i.index_id, NULL, 'SAMPLED') AS p
                WHERE i.object_id = @id AND i.type = 2 AND i.is_disabled = 0 AND i.has_filter = 0
                  AND i.is_hypothetical = 0 AND p.alloc_unit_type_desc = 'IN_ROW_DATA'
                  AND p.index_level = 0 AND p.page_count > 0 AND p.avg_page_space_used_in_percent IS NOT NULL
                GROUP BY i.name HAVING SUM(p.page_count) >= 8;
            END
            """;
        var parameter = command.CreateParameter();
        parameter.ParameterName = "@target";
        parameter.Value = target;
        command.Parameters.Add(parameter);
        await using var reader = await command.ExecuteReaderAsync(token);
        var density = new Dictionary<string, double>();
        while (await reader.ReadAsync(token)) density[reader.GetString(0)] = reader.GetDouble(1);
        return table with
        {
            Indexes = table.Indexes.Select(i => density.TryGetValue(i.Name, out var value)
                ? i with { LeafUtilisation = value } : i).ToArray()
        };
    }
}
