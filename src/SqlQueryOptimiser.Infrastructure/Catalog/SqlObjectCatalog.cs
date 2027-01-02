using System.Data;
using System.Data.Common;
using Microsoft.Data.SqlClient;
using SqlQueryOptimiser.Core;
using SqlQueryOptimiser.Core.Analysis;

namespace SqlQueryOptimiser.Infrastructure;

public sealed class SqlObjectCatalog(IDbConnectionFactory connections) : IObjectCatalog
{
    public async Task<ObjectMetadata?> FindAsync(ObjectName name, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(name);
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrEmpty(name.Name) || name.Name.Length > 128 ||
            name.Schema?.Length > 128 || name.Database?.Length > 128 || name.Server?.Length > 128)
            return null;

        await using var connection = await connections.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        Configure(command, name);
        try
        {
            try
            {
                return await ExecuteAsync(command, cancellationToken);
            }
            catch (SqlException ex) when (ex.Number is 208 or 229 or 297 or 300)
            {
                // Older servers and restricted accounts may lack histogram access.
                command.CommandText = LookupSql(PartitionStats, histogram: false);
                return await ExecuteAsync(command, cancellationToken);
            }
        }
        catch (SqlException ex) when (ex.Number is 229 or 297 or 300)
        {
            // Catalog visibility can exceed permission to read performance statistics.
            command.CommandText = LookupSql(PartitionStats, includeDepth: false);
            try
            {
                return await ExecuteAsync(command, cancellationToken);
            }
            catch (SqlException denied) when (denied.Number is 229 or 297 or 300)
            {
                command.CommandText = LookupSql(CatalogCounts, includeDepth: false);
                return await ExecuteAsync(command, cancellationToken);
            }
        }
    }

    private static async Task<ObjectMetadata?> ExecuteAsync(DbCommand command, CancellationToken token)
    {
        await using var reader = await command.ExecuteReaderAsync(token);
        return await ReadAsync(reader, token);
    }

    internal static void Configure(DbCommand command, ObjectName name)
    {
        command.CommandText = LookupSql(PartitionStats, histogram: true);
        AddParameter(command, "@name", name.Name);
        AddParameter(command, "@schema", name.Schema);
        AddParameter(command, "@database", name.Database);
        AddParameter(command, "@server", name.Server);
    }

    private static void AddParameter(DbCommand command, string key, string? value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = key;
        parameter.DbType = DbType.String;
        parameter.Size = 128;
        parameter.Value = string.IsNullOrEmpty(value) ? DBNull.Value : value;
        command.Parameters.Add(parameter);
    }

    internal static async Task<ObjectMetadata?> ReadAsync(DbDataReader reader, CancellationToken token)
    {
        if (!await reader.ReadAsync(token)) return null;
        var name = new ObjectName(reader.GetString(0), reader.GetString(1), reader.GetString(2));
        var kind = reader.GetString(3).TrimEnd() switch
        {
            "U" => ObjectKind.Table,
            "V" => ObjectKind.View,
            "FN" => ObjectKind.ScalarFunction,
            "IF" => ObjectKind.InlineTableValuedFunction,
            "TF" => ObjectKind.MultiStatementTableValuedFunction,
            var type => throw new InvalidDataException($"Unexpected SQL object type {type}.")
        };
        var definition = reader.IsDBNull(4) ? null : reader.GetString(4);
        long? rows = reader.IsDBNull(5) ? null : reader.GetInt64(5);
        var secured = reader.FieldCount > 6 && reader.GetBoolean(6);

        await reader.NextResultAsync(token);
        var columns = new List<ColumnMetadata>();
        while (await reader.ReadAsync(token))
            columns.Add(new(reader.GetString(0), reader.GetString(1), reader.GetBoolean(2))
            {
                IsComputed = reader.FieldCount > 4 && reader.GetBoolean(4),
                MaxBytes = reader.FieldCount > 3 ? reader.GetInt32(3) : null
            });

        await reader.NextResultAsync(token);
        var indexes = new List<IndexMetadata>();
        var histograms = new Dictionary<int, List<HistogramStep>>();
        var hasRow = await reader.ReadAsync(token);
        while (hasRow)
        {
            var id = reader.GetInt32(0);
            var keys = new List<IndexKey>();
            var included = new List<string>();
            histograms[id] = [];
            indexes.Add(new IndexMetadata(reader.GetString(1), reader.GetString(2), reader.GetBoolean(3),
                keys, included, reader.IsDBNull(4) ? null : reader.GetString(4), reader.GetBoolean(5),
                reader.IsDBNull(10) ? null : reader.GetInt64(10),
                reader.IsDBNull(11) ? null : checked(reader.GetInt64(11) * 8192L),
                reader.IsDBNull(12) ? null : reader.GetInt64(12),
                reader.IsDBNull(13) ? null : reader.GetInt32(13))
            {
                Histogram = histograms[id],
                Compression = reader.FieldCount > 18 && !reader.IsDBNull(18) ? reader.GetInt32(18) switch
                {
                    1 => IndexCompression.Row, 2 => IndexCompression.Page, -1 => IndexCompression.Mixed,
                    _ => IndexCompression.None
                } : IndexCompression.None,
                Statistics = reader.FieldCount > 17 && !reader.IsDBNull(15)
                    ? new(reader.IsDBNull(14) ? null : reader.GetDateTime(14), reader.GetInt64(15),
                        reader.IsDBNull(16) ? null : reader.GetInt64(16),
                        reader.IsDBNull(17) ? null : reader.GetInt64(17)) : null
            });
            do
            {
                if (!reader.IsDBNull(6))
                {
                    if (reader.GetBoolean(7)) included.Add(reader.GetString(6));
                    else if (reader.GetByte(8) > 0) keys.Add(new(reader.GetString(6), reader.GetBoolean(9)));
                }
                hasRow = await reader.ReadAsync(token);
            } while (hasRow && reader.GetInt32(0) == id);
        }
        // Read steps separately so composite indexes do not duplicate histogram rows.
        if (await reader.NextResultAsync(token))
        {
            while (await reader.ReadAsync(token))
            {
                if (!histograms.TryGetValue(reader.GetInt32(0), out var steps)) continue;
                steps.Add(new(reader.IsDBNull(1) ? null : reader.GetValue(1),
                    Convert.ToDouble(reader.GetValue(2)), Convert.ToDouble(reader.GetValue(3)),
                    Convert.ToDouble(reader.GetValue(4)), Convert.ToDouble(reader.GetValue(5))));
            }
            for (var i = 0; i < indexes.Count; i++)
            {
                var steps = indexes[i].Histogram.Where(h => h.High != null).ToArray();
                var distinct = steps.Sum(h => h.Distinct + (h.Equal > 0 ? 1 : 0));
                if (distinct > 0)
                    indexes[i] = indexes[i] with { AverageRowsPerLeadingValue = steps.Sum(h => h.Range + h.Equal) / distinct };
            }
        }
        var foreignKeys = new List<ForeignKeyMetadata>();
        if (await reader.NextResultAsync(token))
        {
            List<ForeignKeyPair>? pairs = null;
            while (await reader.ReadAsync(token))
            {
                var constraint = reader.GetString(0);
                if (pairs == null || foreignKeys[^1].Name != constraint)
                {
                    pairs = [];
                    foreignKeys.Add(new(constraint, new(reader.GetString(1), reader.GetString(2), name.Database),
                        pairs, !reader.GetBoolean(3), reader.GetBoolean(4)));
                }
                pairs.Add(new(reader.GetString(5), reader.GetString(6)));
            }
        }
        return new(name, kind, columns, indexes, definition, rows)
            { ForeignKeys = foreignKeys, HasSecurityPolicy = secured };
    }

    // Aggregate before joining index columns so composite keys and INCLUDEs count once.
    private const string PartitionStats = """
        SELECT index_id, SUM(row_count) AS approx_rows, SUM(used_page_count) AS used_pages,
               SUM(in_row_data_page_count) AS leaf_pages
        FROM sys.dm_db_partition_stats WHERE object_id = @id GROUP BY index_id
        """;

    private const string CatalogCounts = """
        SELECT index_id, SUM(rows) AS approx_rows, CAST(NULL AS bigint) AS used_pages,
               CAST(NULL AS bigint) AS leaf_pages
        FROM sys.partitions WHERE object_id = @id GROUP BY index_id
        """;

    // Never pass a null object ID to this function as SQL Server interprets it as all objects.
    private const string ReadDepth = """
        IF @id IS NOT NULL
        BEGIN
            INSERT @depth (index_id, levels)
            SELECT i.index_id, MAX(CONVERT(int, p.index_depth))
            FROM sys.indexes i
            CROSS APPLY sys.dm_db_index_physical_stats(DB_ID(), @id, i.index_id, NULL, 'LIMITED') p
            WHERE i.object_id = @id AND i.type IN (1, 2) AND i.is_disabled = 0
              AND i.is_hypothetical = 0 AND p.alloc_unit_type_desc = 'IN_ROW_DATA'
            GROUP BY i.index_id;
        END;
        """;

    private const string HistogramSql = """
        SELECT i.index_id, h.range_high_key, h.equal_rows, h.range_rows,
               h.distinct_range_rows, h.average_range_rows
        FROM sys.indexes i
        CROSS APPLY sys.dm_db_stats_histogram(@id, i.index_id) h
        WHERE i.object_id = @id AND i.type IN (1, 2) AND i.is_disabled = 0
          AND i.is_hypothetical = 0 AND (i.has_filter = 0 OR i.filter_definition IS NOT NULL)
        ORDER BY i.index_id, h.step_number;
        """;

    private static string LookupSql(string statistics, bool includeDepth = true, bool histogram = false) => $"""
        DECLARE @id int;
        IF (@database IS NULL OR @database = DB_NAME())
           AND (@server IS NULL OR @server = CONVERT(nvarchar(128), SERVERPROPERTY('ServerName')))
            SET @id = OBJECT_ID(COALESCE(QUOTENAME(@schema) + N'.', N'') + QUOTENAME(@name));

        SELECT o.name, SCHEMA_NAME(o.schema_id), DB_NAME(), o.type, m.definition,
               CASE WHEN o.type = 'U' THEN
                  (SELECT SUM(p.rows) FROM sys.partitions p
                   WHERE p.object_id = o.object_id AND p.index_id IN (0, 1)) END,
               {(histogram ? "CONVERT(bit, CASE WHEN EXISTS (SELECT 1 FROM sys.security_predicates sp WHERE sp.target_object_id=o.object_id) THEN 1 ELSE 0 END)" : "CONVERT(bit,1)")}
        FROM sys.objects o
        LEFT JOIN sys.sql_modules m ON m.object_id = o.object_id
        WHERE o.object_id = @id AND o.type IN ('U','V','FN','IF','TF');

        SELECT c.name, CASE
            WHEN t.is_user_defined = 1 THEN QUOTENAME(SCHEMA_NAME(t.schema_id)) + '.' + QUOTENAME(t.name)
            WHEN t.name IN ('varchar','char','varbinary','binary','nvarchar','nchar')
                THEN CONCAT(t.name, '(', CASE WHEN c.max_length = -1 THEN 'max'
                    ELSE CONVERT(varchar(10), c.max_length / CASE WHEN t.name IN ('nvarchar','nchar') THEN 2 ELSE 1 END) END, ')')
            WHEN t.name IN ('decimal','numeric') THEN CONCAT(t.name, '(', c.precision, ',', c.scale, ')')
            WHEN t.name IN ('datetime2','datetimeoffset','time') THEN CONCAT(t.name, '(', c.scale, ')')
            ELSE t.name END, c.is_nullable, CONVERT(int, c.max_length), c.is_computed
        FROM sys.columns c JOIN sys.types t ON c.user_type_id = t.user_type_id
        WHERE c.object_id = @id ORDER BY c.column_id;

        DECLARE @depth TABLE(index_id int PRIMARY KEY, levels int);
        {(includeDepth ? ReadDepth : "")}

        SELECT i.index_id, i.name, i.type_desc, i.is_unique, i.filter_definition, i.is_disabled,
               c.name, ic.is_included_column, ic.key_ordinal, ic.is_descending_key,
               stats.approx_rows, stats.used_pages,
               CASE WHEN i.type IN (1, 2) AND i.is_disabled = 0 THEN stats.leaf_pages END, d.levels
               {(histogram ? ", sp.last_updated, sp.rows, sp.rows_sampled, sp.modification_counter" : ", NULL, NULL, NULL, NULL")}
               , (SELECT CASE WHEN MIN(p.data_compression) <> MAX(p.data_compression) THEN -1
                              ELSE CONVERT(int, MAX(p.data_compression)) END
                  FROM sys.partitions p WHERE p.object_id = i.object_id AND p.index_id = i.index_id)
        FROM sys.indexes i
        {(histogram ? "OUTER APPLY sys.dm_db_stats_properties(i.object_id, i.index_id) sp" : "")}
        LEFT JOIN @depth d ON d.index_id = i.index_id
        LEFT JOIN ({statistics}) stats ON stats.index_id = i.index_id
        LEFT JOIN sys.index_columns ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id
        LEFT JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
        WHERE i.object_id = @id AND i.index_id > 0 AND i.is_hypothetical = 0
          AND (i.has_filter = 0 OR i.filter_definition IS NOT NULL)
        ORDER BY i.index_id, ic.key_ordinal, ic.index_column_id;
        {(histogram ? HistogramSql : "SELECT 1 WHERE 1=0;")}
        SELECT fk.name,OBJECT_NAME(fk.referenced_object_id),OBJECT_SCHEMA_NAME(fk.referenced_object_id),
               fk.is_not_trusted,fk.is_disabled,COL_NAME(k.parent_object_id,k.parent_column_id),
               COL_NAME(k.referenced_object_id,k.referenced_column_id)
        FROM sys.foreign_keys fk
        JOIN sys.foreign_key_columns k ON k.constraint_object_id=fk.object_id
        WHERE fk.parent_object_id=@id AND fk.is_not_for_replication=0
          AND HAS_PERMS_BY_NAME(QUOTENAME(OBJECT_SCHEMA_NAME(fk.referenced_object_id))+'.'+
              QUOTENAME(OBJECT_NAME(fk.referenced_object_id)), 'OBJECT','VIEW DEFINITION')=1
        ORDER BY fk.object_id,k.constraint_column_id;
        """;
}
