using System.Transactions;
using SqlQueryOptimiser.Core;
using SqlQueryOptimiser.Core.Analysis;
using SqlQueryOptimiser.Infrastructure;

namespace SqlQueryOptimiser.Tests;

[Collection("Compression fixtures")]
public class CardinalityIntegrationTests
{
    [LocalDbFact]
    public async Task VerifiesEveryTableBeforeCountingParameterizedJoinsAndNullableGroups()
    {
        var suffix = Guid.NewGuid().ToString("N");
        var server = new ServerConnection(@"(localdb)\MSSQLLocalDB") { SampleIndexSizes = false, Parameters = QueryParameters.Parse("@id = 1") };
        using var scope = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled);
        await using (var connection = await SqlDatabaseBrowser.Factory(server, "tempdb").OpenAsync())
        {
            await using var command = connection.CreateCommand();
            command.CommandText = $"""
                CREATE TABLE dbo.P{suffix}(Id int PRIMARY KEY);
                CREATE TABLE dbo.C{suffix}(Id int PRIMARY KEY, Pid int NOT NULL, Code int NULL);
                INSERT dbo.P{suffix} VALUES(1),(2);
                INSERT dbo.C{suffix} VALUES(1,1,3),(2,1,3),(3,1,NULL),(4,2,9);
                CREATE INDEX IX ON dbo.C{suffix}(Pid,Code);
                UPDATE STATISTICS dbo.C{suffix} WITH FULLSCAN;
                """;
            await command.ExecuteNonQueryAsync();
        }
        var browser = new SqlDatabaseBrowser();
        var profiler = browser.GetProfiler(server, "tempdb");
        var service = new DependencyService(browser, new ScriptDomQueryParser(), new ScriptDomDependencyAnalyser());
        var sql = $"SELECT c.Code,COUNT_BIG(*) n FROM dbo.P{suffix} p JOIN dbo.C{suffix} c ON p.Id=c.Pid WHERE p.Id=@id GROUP BY c.Code";
        var report = await service.AnalyseAsync(server, "tempdb", sql, default);
        Assert.NotEmpty(report.Cardinality.Stages);
        Assert.All(report.Cardinality.Stages, s => Assert.Null(s.Actual));
        var blocked = await profiler.ProfileAsync(report.Analysis!, ProfilingPolicy.AllowLiveCounts(3));
        Assert.Contains("exceeds", Assert.Single(blocked.Diagnostics).Message);
        Assert.All(blocked.Stages, s => Assert.Null(s.Actual));
        var result = await profiler.ProfileAsync(report.Analysis!, ProfilingPolicy.AllowLiveCounts(4));
        Assert.Empty(result.Diagnostics);
        Assert.Equal(1, Assert.Single(result.Stages, s => s.Operation == "Filter").Actual);
        Assert.Equal(3, Assert.Single(result.Stages, s => s.Operation == "Inner join").Actual);
        Assert.Equal(2, result.Stages.Last().Actual);
        Assert.Contains("@id", result.Stages.Last().CountSql);
    }
}
