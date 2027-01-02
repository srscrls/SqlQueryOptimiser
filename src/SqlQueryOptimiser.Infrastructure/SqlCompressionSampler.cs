using System.Data.Common;
using Microsoft.Data.SqlClient;
using SqlQueryOptimiser.Core.Analysis;

namespace SqlQueryOptimiser.Infrastructure;

/// <summary>Build the equivalent B-tree on a bounded, session-local sample, returning only aggregates.</summary>
internal static class SqlCompressionSampler
{
    private static string Quote(string name) => "[" + name.Replace("]", "]]") + "]";
    private static string Keys(IndexMetadata index) =>
        string.Join(", ", index.OrderedKeys.Select(k => Quote(k.Column) + (k.Descending ? " DESC" : "")));

    internal static async Task<CompressionSample?> ReadAsync(DbConnection connection, ObjectMetadata table,
        IndexMetadata index, CancellationToken token)
    {
        if (index.Compression is not (IndexCompression.Row or IndexCompression.Page) ||
            index.TypeDescription != "NONCLUSTERED" || index.OrderedKeys.Count == 0 ||
            index.FilterPredicate != null || table.Name.Schema == null || table.ApproximateTableRows is not > 0)
            return null;
        var clustered = table.Indexes.FirstOrDefault(i => i.TypeDescription == "CLUSTERED" && !i.IsDisabled);
        var locator = clustered?.OrderedKeys.Select(k => k.Column).ToArray() ?? [];
        var projection = index.OrderedKeys.Select(k => k.Column).Concat(index.IncludedColumns)
            .Concat(locator).Distinct().ToArray();
        var columns = table.Columns.Where(c => projection.Contains(c.Name)).ToArray();
        // Bound temporary payload as well as row count. MAX/LOB values have no reliable upper bound.
        if (columns.Length != projection.Length || columns.Any(c => c.MaxBytes is null or <= 0 ||
            c.SqlType is "text" or "ntext" or "image")) return null;
        var bytes = columns.Sum(c => (long)c.MaxBytes!.Value + 4);
        var limit = Math.Min(32768, 16 * 1024 * 1024 / bytes);
        var temp = "#Size_" + Guid.NewGuid().ToString("N");
        var cluster = clustered == null ? "" :
            $"CREATE {(clustered.IsUnique ? "UNIQUE " : "")}CLUSTERED INDEX C ON {temp} ({Keys(clustered)});";
        var include = index.IncludedColumns.Count == 0 ? "" :
            " INCLUDE (" + string.Join(", ", index.IncludedColumns.Select(Quote)) + ")";
        var sample = table.ApproximateTableRows > 65536 ? " TABLESAMPLE SYSTEM (65536 ROWS) REPEATABLE (42)" : "";
        var mode = index.Compression == IndexCompression.Page ? "PAGE" : "ROW";
        await using var command = connection.CreateCommand();
        command.CommandTimeout = 10;
        command.CommandText = $"""
            SET NOCOUNT ON;
            SELECT TOP ({limit}) {string.Join(", ", projection.Select(Quote))}
            INTO {temp} FROM {Quote(table.Name.Schema)}.{Quote(table.Name.Name)}{sample} OPTION (MAXDOP 1);
            {cluster}
            CREATE {(index.IsUnique ? "UNIQUE " : "")}NONCLUSTERED INDEX N ON {temp} ({Keys(index)}){include}
                WITH (DATA_COMPRESSION = {mode}, MAXDOP = 1);
            DECLARE @id int = OBJECT_ID('tempdb..{temp}');
            DECLARE @index int = (SELECT index_id FROM tempdb.sys.indexes WHERE object_id = @id AND name = 'N');
            IF @id IS NOT NULL AND @index IS NOT NULL
                SELECT index_level, record_count,
                       8096.0 * page_count * avg_page_space_used_in_percent / 100 / NULLIF(record_count, 0) - 2
                FROM sys.dm_db_index_physical_stats(DB_ID('tempdb'), @id, @index, NULL, 'DETAILED')
                WHERE alloc_unit_type_desc = 'IN_ROW_DATA' AND index_level IN (0,1) AND record_count > 0;
            DROP TABLE {temp};
            """;
        try
        {
            await using var reader = await command.ExecuteReaderAsync(token);
            long rows = 0;
            double leaf = 0;
            double? branch = null;
            while (await reader.ReadAsync(token))
            {
                if (Convert.ToInt32(reader.GetValue(0)) == 0)
                {
                    rows = reader.GetInt64(1);
                    leaf = reader.GetDouble(2);
                }
                else branch = reader.GetDouble(2);
            }
            return rows > 0 && leaf > 0 ? new(rows, leaf, branch) : null;
        }
        catch (SqlException error) when (error.Class < 20 && !token.IsCancellationRequested)
        {
            // Missing tempdb permissions, unsupported compression or timeout. Use the ordinary estimate.
            return null;
        }
    }
}
