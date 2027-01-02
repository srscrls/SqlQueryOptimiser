using System.Transactions;
using SqlQueryOptimiser.Core;
using SqlQueryOptimiser.Core.Analysis;
using SqlQueryOptimiser.Infrastructure;

namespace SqlQueryOptimiser.Tests;

[Collection("Compression fixtures")]
public class ViewPruningIntegrationTests
{
    [LocalDbFact]
    public async Task SqlServerTrustAndFilteredUniquenessPreserveAggregateMultiplicity()
    {
        var suffix = Guid.NewGuid().ToString("N");
        var server = new ServerConnection(@"(localdb)\MSSQLLocalDB") { SampleIndexSizes=false };
        var factory = SqlDatabaseBrowser.Factory(server, "tempdb");
        using var scope = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled);
        await using (var connection = await factory.OpenAsync())
        {
            await using var command = connection.CreateCommand();
            command.CommandText = $"""
                CREATE TABLE dbo.Parent{suffix}(Id int PRIMARY KEY);
                CREATE TABLE dbo.Fact{suffix}(ParentId int NOT NULL REFERENCES dbo.Parent{suffix}(Id), Amount int);
                CREATE TABLE dbo.Extra{suffix}(Id int, Enabled bit, Title varchar(10));
                CREATE UNIQUE INDEX UX ON dbo.Extra{suffix}(Id) WHERE Enabled=1;
                INSERT dbo.Parent{suffix} VALUES(1),(2);
                INSERT dbo.Fact{suffix} VALUES(1,10),(1,10),(2,30);
                INSERT dbo.Extra{suffix} VALUES(1,1,'yes'),(1,0,'no'),(1,0,'no');
                """;
            await command.ExecuteNonQueryAsync();
            command.CommandText = $"""
                CREATE VIEW dbo.V{suffix} AS SELECT p.Id,f.Amount,e.Title
                FROM dbo.Fact{suffix} f INNER JOIN dbo.Parent{suffix} p ON p.Id=f.ParentId
                LEFT JOIN dbo.Extra{suffix} e ON e.Id=p.Id AND e.Enabled=1
                """;
            await command.ExecuteNonQueryAsync();
        }
        var browser = new SqlDatabaseBrowser();
        var table = await browser.GetCatalog(server,"tempdb").FindAsync(new($"Fact{suffix}","dbo"));
        Assert.True(Assert.Single(table!.ForeignKeys).Trusted);
        Assert.False(table.Columns[0].IsNullable);
        var sql = $"SELECT SUM(v.Amount) FROM dbo.V{suffix} v";
        var parsed = new ScriptDomQueryParser().Parse(sql);
        var expanded = await new ScriptDomQueryExpander(browser.GetCatalog(server,"tempdb")).ExpandAsync(parsed.Query!);
        Assert.Single(expanded.UnderlyingTables);
        Assert.Equal(2,expanded.ViewJoins.Count(j => j.Decision=="Removed"));
        await using var check = await factory.OpenAsync();
        await using var query = check.CreateCommand();
        query.CommandText = sql;
        Assert.Equal(50,await query.ExecuteScalarAsync());
        query.CommandText = expanded.ExpandedSql;
        Assert.Equal(50,await query.ExecuteScalarAsync());
    }
}
