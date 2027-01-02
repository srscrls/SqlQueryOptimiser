using System.Transactions;
using SqlQueryOptimiser.Core;
using SqlQueryOptimiser.Core.Analysis;
using SqlQueryOptimiser.Infrastructure;
using SqlQueryOptimiser.ViewModels;

namespace SqlQueryOptimiser.Tests;

[Collection("Compression fixtures")]
public class QueryBlockExecutionTests
{
    [LocalDbFact]
    public async Task SqlServerReturnsSameColumnNamesValuesAndMultiplicityAfterRewriting()
    {
        var server = new ServerConnection(@"(localdb)\MSSQLLocalDB") { SampleIndexSizes = false };
        var factory = SqlDatabaseBrowser.Factory(server, "tempdb");
        var table = "dbo.Blocks" + Guid.NewGuid().ToString("N");
        using var scope = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled);
        await using (var connection = await factory.OpenAsync())
        {
            await using var command = connection.CreateCommand();
            command.CommandText = $"CREATE TABLE {table}(Id int, Team int); INSERT {table} VALUES (1,1),(1,1),(2,1),(3,NULL),(4,2)";
            await command.ExecuteNonQueryAsync();
        }
        var service = new DependencyService(new SqlDatabaseBrowser(), new ScriptDomQueryParser(), new ScriptDomDependencyAnalyser());
        foreach (var sql in new[]
        {
            $"SELECT d.k FROM (SELECT Id AS k, Team FROM {table} WHERE Team=1 OR Team IS NULL) d WHERE d.k<2 OR d.k=3",
            $"WITH c(k) AS (SELECT Id FROM {table} WHERE Team=1) SELECT c.k FROM {table} p JOIN c ON p.Id=c.k",
            $"SELECT d.n FROM (SELECT Team AS k, COUNT(*) AS n FROM {table} GROUP BY Team) d WHERE d.k=1 AND d.n>1"
        })
        {
            var report = await service.AnalyseAsync(server, "tempdb", sql, default);
            var rewrite = report.Analysis!.Query.Blocks.RewrittenSql;
            Assert.NotNull(rewrite);
            Assert.Equal(await Execute(sql), await Execute(rewrite));
        }

        async Task<string[]> Execute(string sql)
        {
            await using var connection = await factory.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = sql;
            await using var reader = await command.ExecuteReaderAsync();
            var values = new List<string>();
            while (await reader.ReadAsync()) values.Add(reader.GetName(0) + "=" + reader.GetValue(0));
            Assert.NotEmpty(values);
            return values.Order().ToArray();
        }
    }
}
