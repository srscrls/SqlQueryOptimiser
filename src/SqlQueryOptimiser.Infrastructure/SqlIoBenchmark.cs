using System.Data;
using System.Data.Common;
using SqlQueryOptimiser.Core;

namespace SqlQueryOptimiser.Infrastructure;

public sealed class SqlIoBenchmark(IDbConnectionFactory connections) : IIoBenchmark
{
    public async Task<BenchmarkResult> RunAsync(int pages, CancellationToken token)
    {
        if (!BenchmarkResult.Sizes.Contains(pages)) throw new ArgumentOutOfRangeException(nameof(pages));
        token.ThrowIfCancellationRequested();

        // One unpooled session per size. Disconnecting also removes both temporary tables on cancellation.
        await using var connection = await connections.OpenAsync(token);
        await using var setup = connection.CreateCommand();
        setup.CommandTimeout = 900;
        // Create outside parameterised sp_executesql so the tables survive the setup batch.
        setup.CommandText = """
            SET NOCOUNT ON;
            CREATE TABLE #IOBenchmark (Id int NOT NULL PRIMARY KEY CLUSTERED, Payload char(7000) NOT NULL);
            CREATE TABLE #RandomIds (Position int NOT NULL PRIMARY KEY CLUSTERED, Id int NOT NULL);
            """;
        await setup.ExecuteNonQueryAsync(token);
        setup.CommandText = Populate;
        var count = setup.CreateParameter();
        count.ParameterName = "@pages";
        count.DbType = DbType.Int32;
        count.Value = pages;
        setup.Parameters.Add(count);
        await setup.ExecuteNonQueryAsync(token);

        var repeats = Math.Max(1, 10_000 / pages);
        var baseline = await MeasureAsync(connection, Scan, repeats, token);
        var warm = await MeasureAsync(connection, Seek, repeats, token);
        if (baseline.Checksum != warm.Checksum) throw new InvalidDataException("Warm-up checksums differ.");

        var scans = new double[4];
        var seeks = new double[4];
        for (var pair = 0; pair < scans.Length; pair++)
        {
            for (var step = 0; step < 2; step++)
            {
                var scan = (pair + step) % 2 == 0;
                var sample = await MeasureAsync(connection, scan ? Scan : Seek, repeats, token);
                if (sample.Checksum != baseline.Checksum) throw new InvalidDataException("Benchmark checksums differ.");
                (scan ? scans : seeks)[pair] = sample.Milliseconds;
            }
        }
        Array.Sort(scans);
        Array.Sort(seeks);
        return new(pages, (scans[1] + scans[2]) / 2, (seeks[1] + seeks[2]) / 2);
    }

    private static async Task<(double Milliseconds, long Checksum)> MeasureAsync(
        DbConnection connection, string workload, int repeats, CancellationToken token)
    {
        await using var command = connection.CreateCommand();
        command.CommandTimeout = 900;
        command.CommandText = $"""
            DECLARE @result bigint, @n int = {repeats}, @started datetime2(7) = SYSUTCDATETIME();
            WHILE @n > 0
            BEGIN
                {workload}
                SET @n -= 1;
            END;
            SELECT DATEDIFF_BIG(MICROSECOND, @started, SYSUTCDATETIME()), @result;
            """;
        await using var reader = await command.ExecuteReaderAsync(token);
        if (!await reader.ReadAsync(token)) throw new InvalidDataException("Missing benchmark result.");
        return (reader.GetInt64(0) / (1000d * repeats), reader.GetInt64(1));
    }

    private const string Populate = """
        DECLARE @offset int = 0;
        WHILE @offset < @pages
        BEGIN
            ;WITH digits(n) AS (SELECT n FROM (VALUES(0),(1),(2),(3),(4),(5),(6),(7),(8),(9)) v(n)),
            ids AS (SELECT @offset+100*a.n+10*b.n+c.n+1 AS id FROM digits a CROSS JOIN digits b CROSS JOIN digits c)
            INSERT #IOBenchmark (Id, Payload)
            SELECT TOP (1000) id, CONVERT(char(7000), REPLICATE(CONVERT(varchar(12),id)+'|', 3500))
            FROM ids WHERE id <= @pages ORDER BY id OPTION (MAXDOP 1);
            SET @offset += 1000;
        END;
        INSERT #RandomIds (Position, Id)
        SELECT ROW_NUMBER() OVER (ORDER BY NEWID()), Id FROM #IOBenchmark OPTION (MAXDOP 1);
        """;

    private const string Scan = """
        SELECT @result = SUM(CONVERT(bigint, CHECKSUM(Payload)))
        FROM #IOBenchmark WITH (FORCESCAN)
        OPTION (MAXDOP 1);
        """;

    private const string Seek = """
        SELECT @result = SUM(CONVERT(bigint, CHECKSUM(b.Payload)))
        FROM #RandomIds r WITH (INDEX(1), FORCESCAN)
        INNER JOIN #IOBenchmark b WITH (FORCESEEK) ON b.Id = r.Id
        OPTION (FORCE ORDER, LOOP JOIN, MAXDOP 1);
        """;
}
