using SqlQueryOptimiser.Core;
using SqlQueryOptimiser.Core.Analysis;
using SqlQueryOptimiser.Infrastructure;
using SqlQueryOptimiser.ViewModels;

namespace SqlQueryOptimiser.Tests;

public class QueryComparisonTests
{
    private static readonly ServerConnection Local = new(@"(localdb)\MSSQLLocalDB");

    [LocalDbFact]
    public async Task GeneratedJoinMatchesThePlannedTablesOnLocalDb()
    {
        var prefix = "Compare" + Guid.NewGuid().ToString("N");
        var left = prefix + "A";
        var right = prefix + "B";
        await using var connection = await SqlDatabaseBrowser.Factory(Local, "tempdb").OpenAsync();
        await using var command = connection.CreateCommand();
        try
        {
            command.CommandText = $"""
                CREATE TABLE dbo.[{left}] (Id int PRIMARY KEY, Title varchar(20));
                CREATE TABLE dbo.[{right}] (Id int PRIMARY KEY, Price int);
                INSERT dbo.[{left}] VALUES (1,'One'), (2,'Two');
                INSERT dbo.[{right}] VALUES (1,100), (2,200);
                """;
            await command.ExecuteNonQueryAsync();
            var sql = $"SELECT a.Title, b.Price FROM dbo.[{left}] a JOIN dbo.[{right}] b ON a.Id=b.Id";
            var service = new DependencyService(new SqlDatabaseBrowser(), new ScriptDomQueryParser(),
                new ScriptDomDependencyAnalyser());
            var report = await service.AnalyseAsync(Local, "tempdb", sql, default);
            var costs = new FilterCostsViewModel();
            costs.Load(report);
            var query = report.Analysis!.Query;
            var preview = new OptimisedSqlGenerator().Generate(query, costs.Plan);
            Assert.True(preview.Sql.Length > 0, preview.Message);
            var measurements = await new SqlQueryComparisonService().CompareAsync(Local, "tempdb", sql, preview.Sql, default);
            Assert.Equal(2, measurements.Original.Rows);
            Assert.Equal(2, measurements.Optimised.Rows);
            var results = new ComparisonResults(measurements, ComparisonResults.Estimates(query, costs.Plan));
            Assert.Equal(costs.Plan.Pages, results.Reads[0].Estimated);
            foreach (var name in new[] { left, right })
            {
                var table = results.Reads.Single(r => r.Table == name);
                Assert.True(table.Original > 0 && table.Optimised > 0 && table.Estimated > 0);
                Assert.Equal(table.Optimised - table.Estimated, table.Error);
            }
        }
        finally
        {
            command.CommandText = $"DROP TABLE IF EXISTS dbo.[{left}], dbo.[{right}]";
            await command.ExecuteNonQueryAsync();
        }
    }

    [LocalDbFact]
    public async Task CapturesBothExecutionsOnLocalDb()
    {
        var service = new SqlQueryComparisonService();
        var result = await service.CompareAsync(Local, "tempdb",
            "SELECT object_id FROM sys.objects", "SELECT TOP (1) object_id FROM sys.objects", default);
        Assert.True(result.Original.Rows > 1);
        Assert.Equal(1, result.Optimised.Rows);
        Assert.All(new[] { result.Original, result.Optimised }, m =>
        {
            Assert.True(m.LogicalReads > 0);
            Assert.True(m.CpuMilliseconds >= 0);
            Assert.True(m.ElapsedMilliseconds >= 0);
        });
    }

    [Theory]
    [InlineData("DELETE FROM T")]
    [InlineData("SELECT * INTO #T FROM T")]
    [InlineData("SELECT 1; SELECT 2")]
    [InlineData("SELECT NEXT VALUE FOR dbo.counter")]
    [InlineData("SELECT 1\nGO\nSELECT 2")]
    public async Task RejectsUnsafeSecondBatchBeforeOpeningConnection(string sql)
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new SqlQueryComparisonService().CompareAsync(new("unused"), "unused", "SELECT 1", sql, default));
    }

    [Fact]
    public async Task CancelledBeforeOpeningConnection()
    {
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new SqlQueryComparisonService().CompareAsync(Local, "tempdb", "SELECT 1", "SELECT 1", new(true)));
    }

    [Fact]
    public void AddsRepeatedReadAndLobCountsAndExcludesCompilation()
    {
        var stats = new ExecutionStatistics();
        stats.Record(3613, "SQL Server parse and compile time: CPU time = 99 ms, elapsed time = 111 ms.");
        stats.Record(3612, "SQL Server Execution Times:\n CPU time = 5 ms,  elapsed time = 7 ms.");
        for (int i = 0; i < 2; i++)
            stats.Record(3615, "Table 'O'Brien'. Scan count 1, logical reads 10, physical reads 3, read-ahead reads 20, lob logical reads 2, lob physical reads 0.");
        var m = stats.Finish(100);
        Assert.Equal(24, m.ReadsByTable["O'Brien"]);
        Assert.Equal(5, m.CpuMilliseconds);
        Assert.Equal(7, m.ElapsedMilliseconds);
    }

    [Fact]
    public void UnrecognisedMessagesDoNotSilentlyProduceZero()
    {
        var stats = new ExecutionStatistics();
        Assert.Throws<InvalidOperationException>(() => stats.Finish(1));
        stats.Record(3612, "CPU time = 0 ms, elapsed time = 0 ms.");
        stats.Record(3615, "Unsupported format");
        Assert.Throws<InvalidOperationException>(() => stats.Finish(1));
    }

    [Fact]
    public void ComparesTotalsPercentagesAndMissingTables()
    {
        var first = new QueryMeasurement(1, 0, 100, new Dictionary<string, long> { ["A"] = 100 });
        var second = new QueryMeasurement(2, 3, 40, new Dictionary<string, long> { ["A"] = 45, ["Worktable"] = 5 });
        var vm = new ComparisonResults(new(first, second), new Dictionary<string, double> { ["A"] = 40 });
        Assert.Equal(-0.5, vm.Metrics[0].Change);
        Assert.Null(vm.Metrics[1].Change);
        Assert.Equal(10d, vm.Reads[0].Error);
        Assert.Equal(0.25, vm.Reads[0].RelativeError);
        Assert.Equal(5d, vm.Reads[1].Error);
        Assert.Null(vm.Reads[2].Estimated);
        Assert.Contains("differ", vm.Message);
    }
}
