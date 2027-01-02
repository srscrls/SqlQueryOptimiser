using SqlQueryOptimiser.Core;
using SqlQueryOptimiser.Core.Analysis;

namespace SqlQueryOptimiser.Infrastructure;

internal sealed class SqlCpuCalibration(IDbConnectionFactory factory)
{
    // Each trial consumes every row via an assignment. No fixture data leaves the session.
    private static readonly (string Name, string Sql)[] Trials =
    [
        ("Scan", "SELECT @v=SUM(CONVERT(bigint,val)) FROM #cpu OPTION(MAXDOP 1)"),
        // Range probes amortise loop startup over 16 rows. The point-probe trial isolates extra loop work.
        ("Seek", "SELECT @v=SUM(CONVERT(bigint,c.val)) FROM #ranges i JOIN #cpu c WITH(FORCESEEK) ON c.id BETWEEN i.id AND i.id+15 OPTION(FORCE ORDER,LOOP JOIN,MAXDOP 1)"),
        ("OrderedScan", "SELECT @v=SUM(CONVERT(bigint,val)) FROM #ordered OPTION(MAXDOP 1)"),
        ("Stream", "SELECT @v=SUM(n+bucket) FROM (SELECT bucket, SUM(CONVERT(bigint,val)) n FROM #ordered GROUP BY bucket) d OPTION(ORDER GROUP,MAXDOP 1)"),
        ("Group", "SELECT @v=SUM(n+k) FROM (SELECT val%1024 k,SUM(CONVERT(bigint,id)) n FROM #cpu GROUP BY val%1024) d OPTION(HASH GROUP,MAXDOP 1)"),
        ("Hash", "SELECT @v=SUM(CONVERT(bigint,c.val)) FROM #ids i JOIN #cpu c ON c.id=i.id OPTION(HASH JOIN,MAXDOP 1)"),
        ("Loop", "SELECT @v=SUM(CONVERT(bigint,c.val)+i.id) FROM #ids i JOIN #cpu c WITH(FORCESEEK) ON c.id=i.id OPTION(FORCE ORDER,LOOP JOIN,MAXDOP 1)"),
        ("Insert", "SELECT id,val INTO #load FROM #cpu OPTION(MAXDOP 1); DROP TABLE #load"),
        ("Sort", "SELECT @v=SUM(CONVERT(bigint,val)) FROM (SELECT TOP (9223372036854775807) val FROM #cpu ORDER BY val) d OPTION(MAXDOP 1)"),
        ("Build", "SELECT id,val INTO #build FROM #cpu OPTION(MAXDOP 1); CREATE CLUSTERED INDEX cx ON #build(val) WITH(MAXDOP=1); DROP TABLE #build")
    ];

    public async Task<CpuProfile> MeasureAsync(string server, CancellationToken token)
    {
        await using var connection = await factory.OpenAsync(token);
        await using var command = connection.CreateCommand();
        command.CommandTimeout = 90;
        command.CommandText = """
            SET NOCOUNT ON;
            CREATE TABLE #cpu(id int NOT NULL PRIMARY KEY, val int NOT NULL);
            WITH digits AS (SELECT n FROM (VALUES(0),(1),(2),(3),(4),(5),(6),(7)) v(n)),
            numbers AS (SELECT TOP (65536) CONVERT(int,ROW_NUMBER() OVER(ORDER BY (SELECT NULL))) n
                FROM digits a CROSS JOIN digits b CROSS JOIN digits c CROSS JOIN digits d CROSS JOIN digits e CROSS JOIN digits f)
            INSERT #cpu SELECT n,(n*7919)%65536 FROM numbers OPTION(MAXDOP 1);
            SELECT id INTO #ids FROM #cpu;
            SELECT id INTO #ranges FROM #cpu WHERE id%16=1;
            SELECT id/64 bucket,val INTO #ordered FROM #cpu;
            CREATE CLUSTERED INDEX cx ON #ordered(bucket);
            """;
        await command.ExecuteNonQueryAsync(token);
        async Task<double> CpuTime()
        {
            command.CommandText = "SELECT cpu_time FROM sys.dm_exec_sessions WHERE session_id=@@SPID";
            return Convert.ToDouble(await command.ExecuteScalarAsync(token));
        }

        var times = new Dictionary<string, double>();
        foreach (var (name, sql) in Trials)
        {
            var repeats = name == "Scan" ? 48 : name == "Loop" ? 4 : 16;
            var measured = new List<double>();
            for (var trial = 0; trial < 3; trial++)
            {
                // Session counters include completed requests. Sample outside the workload batch.
                var start = await CpuTime();
                command.CommandText = $"""
                    DECLARE @v bigint, @i int=0;
                    WHILE @i < {repeats}
                    BEGIN
                        {sql};
                        SET @i+=1;
                    END;
                    """;
                await command.ExecuteNonQueryAsync(token);
                var milliseconds = await CpuTime() - start;
                measured.Add(milliseconds / (64 * repeats));
            }
            times[name] = measured.Order().ElementAt(1);
        }
        return CpuProfile.FromMeasurements(server, times);
    }
}
