using System.Transactions;
using SqlQueryOptimiser.Core.Analysis;
using SqlQueryOptimiser.Infrastructure;

namespace SqlQueryOptimiser.Tests;

public class LocalDbFactAttribute : FactAttribute
{
    public LocalDbFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("RUN_LOCALDB_TESTS") != "1")
            Skip = "Set RUN_LOCALDB_TESTS=1 to run against MSSQLLocalDB.";
    }
}

public class SqlObjectCatalogIntegrationTests
{
    [LocalDbFact]
    public async Task SamplingIsOptionalAndCountsNullPayloadsAsZero()
    {
        var server = new SqlQueryOptimiser.Core.ServerConnection(@"(localdb)\MSSQLLocalDB");
        var browser = new SqlDatabaseBrowser();
        var name = "Sizing" + Guid.NewGuid().ToString("N");
        using var scope = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled);
        await using (var connection = await SqlDatabaseBrowser.Factory(server, "tempdb").OpenAsync())
        {
            await using var command = connection.CreateCommand();
            command.CommandText = $"""
                CREATE TABLE dbo.[{name}] (Id int IDENTITY PRIMARY KEY, [N]]ote] nvarchar(20), Pad char(500));
                INSERT dbo.[{name}] ([N]]ote], Pad)
                SELECT v.note, 'x' FROM (VALUES (N'abc '), (NULL)) v(note)
                CROSS JOIN (SELECT TOP (200) 1 AS n FROM sys.all_objects) t;
                CREATE INDEX IX_Pad ON dbo.[{name}] (Pad);
                """;
            await command.ExecuteNonQueryAsync();
        }
        var plain = (await browser.GetCatalog(server with { SampleIndexSizes = false }, "tempdb").FindAsync(new(name, "dbo")))!;
        Assert.All(plain.Columns, c => Assert.Null(c.AverageBytes));
        Assert.All(plain.Indexes, i => Assert.Null(i.LeafUtilisation));
        var sampled = (await browser.GetCatalog(server, "tempdb").FindAsync(new(name, "dbo")))!;
        Assert.Equal(4d, sampled.Columns.Single(c => c.Name == "N]ote").AverageBytes);
        Assert.InRange(sampled.Indexes.Single(i => i.Name == "IX_Pad").LeafUtilisation!.Value, 0.01, 1);
    }

    [LocalDbFact]
    public async Task WideClusteredKeyCreatesIntermediateLevels()
    {
        var server = new SqlQueryOptimiser.Core.ServerConnection(@"(localdb)\MSSQLLocalDB");
        var factory = SqlDatabaseBrowser.Factory(server, "tempdb");
        var name = "WideIndex" + Guid.NewGuid().ToString("N");
        using var scope = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled);
        await using (var connection = await factory.OpenAsync())
        {
            await using var command = connection.CreateCommand();
            command.CommandText = $"""
                CREATE TABLE dbo.[{name}] (Id char(500) PRIMARY KEY CLUSTERED, Payload char(7000) NOT NULL);
                WITH digits(n) AS (SELECT n FROM (VALUES (0),(1),(2),(3),(4),(5),(6),(7),(8),(9)) t(n))
                INSERT dbo.[{name}] SELECT CONVERT(char(500), a.n*10+b.n), 'x'
                FROM digits a CROSS JOIN digits b;
                """;
            await command.ExecuteNonQueryAsync();
        }
        var metadata = await new SqlObjectCatalog(factory).FindAsync(new(name, "dbo"));
        Assert.NotNull(metadata);
        var index = Assert.Single(metadata.Indexes);
        Assert.Equal(100, index.LeafPages);
        Assert.True(index.Depth >= 3);
        Assert.Equal(index.Depth - 2, index.IntermediateLevels);
        Assert.True(index.IsUnique);
    }

    [LocalDbFact]
    public async Task ReadsCatalogFromTransactionalFixtures()
    {
        var server = new SqlQueryOptimiser.Core.ServerConnection(@"(localdb)\MSSQLLocalDB");
        var factory = SqlDatabaseBrowser.Factory(server, "tempdb");
        var catalog = new SqlObjectCatalog(factory);
        var browser = new SqlDatabaseBrowser();
        Assert.Contains("tempdb", await browser.ListAsync(server, default));
        var table = "Catalog" + Guid.NewGuid().ToString("N");
        // Sequential connections enlist in the same scope. Disposal rolls back all fixtures.
        using var scope = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled);
        await using (var connection = await factory.OpenAsync())
        {
            await using var command = connection.CreateCommand();
            command.CommandText = $"""
                CREATE TABLE dbo.[{table}] (Id int PRIMARY KEY, Price decimal(12,2), Notes nvarchar(25));
                CREATE INDEX IX ON dbo.[{table}] (Price DESC) INCLUDE (Notes) WHERE Price IS NOT NULL;
                CREATE INDEX IX_Cover ON dbo.[{table}] (Price) INCLUDE (Notes);
                INSERT dbo.[{table}] (Id, Price) VALUES (1,10),(2,NULL);
                """;
            await command.ExecuteNonQueryAsync();
            command.CommandText = $"CREATE VIEW dbo.[{table}View] AS SELECT Id, Notes, Price FROM dbo.[{table}]";
            await command.ExecuteNonQueryAsync();
            command.CommandText = $"CREATE FUNCTION dbo.[{table}Fn]() RETURNS int AS BEGIN RETURN 1 END";
            await command.ExecuteNonQueryAsync();
        }

        var result = await catalog.FindAsync(new(table, "dbo", "tempdb"));
        Assert.NotNull(result);
        Assert.Equal(2, result.ApproximateTableRows);
        Assert.Equal(["int", "decimal(12,2)", "nvarchar(25)"], result.Columns.Select(c => c.SqlType));
        Assert.Equal(3, result.Indexes.Count);
        var index = result.Indexes.Single(i => i.Name == "IX");
        Assert.Equal(new IndexKey("Price", true), Assert.Single(index.OrderedKeys));
        Assert.Equal("Notes", Assert.Single(index.IncludedColumns));
        Assert.NotNull(index.FilterPredicate);
        Assert.Equal(1, index.ApproximateRows);
        Assert.Equal(2, result.Indexes.Single(i => i.Name == "IX_Cover").ApproximateRows);
        Assert.All(result.Indexes, i =>
        {
            Assert.Equal(1, i.LeafPages);
            Assert.Equal(1, i.Depth);
            Assert.Equal(0, i.IntermediateLevels);
            Assert.True(i.UsedBytes > 0);
            Assert.Equal(0L, i.UsedBytes % 8192L);
        });
        var view = await catalog.FindAsync(new(table + "View"));
        Assert.NotNull(view);
        Assert.Equal(ObjectKind.View, view.Kind);
        Assert.Contains("SELECT Id", view.DefinitionSql);
        Assert.Null(view.ApproximateTableRows);
        var parsed = new ScriptDomQueryParser().Parse($"SELECT Id, Notes, dbo.[{table}Fn]() FROM dbo.[{table}View] WHERE Price > 0");
        Assert.NotNull(parsed.Query);
        var expanded = await new ScriptDomQueryExpander(catalog).ExpandAsync(parsed.Query);
        Assert.Empty(expanded.Diagnostics);
        Assert.Equal(table, Assert.Single(expanded.UnderlyingTables).Name.Name);
        Assert.Contains("RETURN 1", expanded.ExpandedSql);
        var analysis = new ScriptDomDependencyAnalyser().Analyse(expanded);
        Assert.Empty(analysis.Diagnostics);
        var dependency = Assert.Single(analysis.Dependencies);
        Assert.Equal(["Id", "Price", "Notes"], dependency.Columns.Select(c => c.Name));
        Assert.Contains(ColumnUse.Filter, dependency.Columns[1].Uses);
        Assert.Contains("IX_Cover", dependency.CandidateIndexes);
        Assert.DoesNotContain("IX", dependency.CandidateIndexes);
        Assert.Equal(SeekPotential.Yes, dependency.Seeks["IX_Cover"].Potential);
        Assert.Contains("Price: range", dependency.Seeks["IX_Cover"].Reason);
        Assert.Equal(SeekPotential.Unknown, dependency.Seeks["IX"].Potential);
        var service = new DependencyService(browser, new ScriptDomQueryParser(), new ScriptDomDependencyAnalyser());
        var report = await service.AnalyseAsync(server, "tempdb", parsed.Query.Sql, default);
        Assert.Empty(report.Diagnostics);
        Assert.NotNull(report.Analysis);
        Assert.Contains("IX_Cover", Assert.Single(report.Analysis.Dependencies).CandidateIndexes);
        var function = await catalog.FindAsync(new(table + "Fn", "dbo"));
        Assert.NotNull(function);
        Assert.Equal(ObjectKind.ScalarFunction, function.Kind);
        Assert.Contains("RETURN 1", function.DefinitionSql);
        Assert.Null(await catalog.FindAsync(new(table, "dbo", "master")));
        Assert.Null(await catalog.FindAsync(new(table + "Missing")));
    }
}
