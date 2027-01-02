using SqlQueryOptimiser.Core;
using SqlQueryOptimiser.Core.Analysis;
using SqlQueryOptimiser.Infrastructure;
using SqlQueryOptimiser.ViewModels;

namespace SqlQueryOptimiser.Tests;

public class MaterialisationTests
{
    private static async Task<BlockReport> Analyse(string sql)
    {
        var parsed = new ScriptDomQueryParser().Parse(sql);
        Assert.NotNull(parsed.Query);
        var expanded = await new ScriptDomQueryExpander(new QueryBlockTests()).ExpandAsync(parsed.Query);
        return new ScriptDomDependencyAnalyser().Analyse(expanded).Query.Blocks;
    }

    private static IMaterialisationPlan Plan(BlockReport report)
    {
        Assert.True(report.Materialisation != null, report.MaterialisationMessage);
        return report.Materialisation;
    }

    [Fact]
    public async Task RepeatedCteIsBuiltOnceWithConsumerKeyAndAliasList()
    {
        var report = await Analyse("""
            WITH c(k, v) AS (SELECT Team, Label FROM People)
            SELECT a.v FROM c a JOIN c b ON a.k=b.k
            """);
        var plan = Plan(report);
        var stage = Assert.Single(plan.Steps);
        Assert.Equal(2, stage.Uses);
        Assert.Equal("k", stage.IndexKeys);
        Assert.Equal(1000, stage.Rows);
        Assert.Equal(4, stage.Pages);
        Assert.Contains("AS [stage] ([k], [v])", plan.Sql);
        Assert.Contains("FROM [#sqo_2] AS [a] JOIN [#sqo_2] AS [b]", plan.Sql);
        Assert.DoesNotContain("UNIQUE", plan.Sql);
        Assert.EndsWith("DROP TABLE [#sqo_2];", plan.Sql);
        var vm = new QueryBlocksViewModel();
        vm.Load(report);
        Assert.Same(plan, vm.Materialisation);
        vm.Load(null);
        Assert.Null(vm.Materialisation);
    }

    [Fact]
    public async Task StagesNestedInputsInDependencyOrderAndCleansUpInReverse()
    {
        var report = await Analyse("""
            WITH c AS (SELECT Id, Team FROM People),
                 d AS (SELECT Team, COUNT(*) AS n FROM c GROUP BY Team)
            SELECT x.n FROM (SELECT n FROM d WHERE d.Team=1) x
            """);
        var plan = Plan(report);
        Assert.Equal(["c", "d", "x"], plan.Steps.Select(s => s.Source));
        Assert.Contains("FROM [#sqo_2] AS [c]", plan.Sql);
        Assert.Contains("FROM [#sqo_3] AS [d]", plan.Sql);
        Assert.DoesNotContain("WITH c", plan.Sql);
        Assert.EndsWith("DROP TABLE [#sqo_2];", plan.Sql);
    }

    [Fact]
    public async Task SingleConsumerFiltersDuringLoadWithoutBuildingARedundantIndex()
    {
        var plan = Plan(await Analyse("SELECT x.k FROM (SELECT Id AS k FROM Teams) x WHERE x.k=@id"));
        Assert.Equal("Heap", plan.Steps.Single().IndexKeys);
        Assert.Contains("AS [x] ([k])\nWHERE x.k=@id;", plan.Sql);
        Assert.Equal(2, plan.Sql.Split("WHERE x.k=@id").Length - 1);
        Assert.Equal(1, plan.Steps.Single().Rows);
    }

    [Theory]
    [InlineData("SELECT Id FROM People WHERE Team IN (SELECT Id FROM Teams)", "Id")]
    [InlineData("SELECT Id FROM People WHERE EXISTS (SELECT 1 FROM Teams)", "Heap")]
    [InlineData("SELECT (SELECT MAX(Id) FROM Teams) AS biggest", "Heap")]
    [InlineData("SELECT d.Id FROM (SELECT Id FROM Teams) d WHERE d.Id = @id", "Heap")]
    [InlineData("SELECT d.Id FROM (SELECT Id FROM Teams UNION ALL SELECT Id FROM People) d WHERE d.Id=2", "Heap")]
    public async Task StagesIndependentSubqueries(string sql, string key)
    {
        var plan = Plan(await Analyse(sql));
        Assert.Equal(key, Assert.Single(plan.Steps).IndexKeys);
        Assert.Equal(key != "Heap", plan.Sql.Contains("CREATE CLUSTERED INDEX"));
    }

    [Fact]
    public async Task ApplyMovesEqualityKeysAndLeavesLocalFilters()
    {
        var report = await Analyse("""
            SELECT p.Id, x.Label FROM People p CROSS APPLY
            (SELECT t.Label FROM Teams t WHERE t.Id=p.Team AND p.Id=t.Team AND t.Id>0) x
            """);
        var plan = Plan(report);
        Assert.Contains("INNER JOIN", report.RewrittenSql);
        Assert.DoesNotContain("APPLY", report.RewrittenSql);
        Assert.Contains("[x].[__join1] = [p].[Team] AND [x].[__join2] = [p].[Id]", plan.Sql);
        Assert.Contains("WHERE (t.Id>0)", plan.Sql);
        Assert.Contains("WHERE (t.Id>0)", report.RewrittenSql);
        Assert.Equal("__join1, __join2", plan.Steps.Single().IndexKeys);
        Assert.Null(plan.Steps.Single().Rows);
    }

    [Theory]
    [InlineData("SELECT p.Id FROM People p WHERE EXISTS (SELECT 1 FROM Teams t WHERE t.Id=p.Id)")]
    [InlineData("SELECT p.Id FROM People p CROSS APPLY (SELECT TOP (1) Id FROM Teams t WHERE t.Team=p.Id ORDER BY Id) x")]
    [InlineData("SELECT p.Id FROM People p OUTER APPLY (SELECT Id FROM Teams t WHERE t.Team=p.Id) x")]
    [InlineData("SELECT p.Id FROM People p CROSS APPLY (SELECT COUNT(*) n FROM Teams t WHERE t.Team=p.Id) x")]
    [InlineData("SELECT p.Id FROM People p CROSS APPLY (SELECT t.Id FROM Teams t WHERE t.Team=p.Id OR t.Id=3) x")]
    [InlineData("SELECT * FROM People p CROSS APPLY (SELECT t.Id FROM Teams t WHERE t.Team=p.Id) x")]
    [InlineData("WITH c AS (SELECT NEWID() AS v FROM Teams) SELECT a.v FROM c a CROSS JOIN c b")]
    [InlineData("WITH c AS (SELECT 1 AS n UNION ALL SELECT n+1 FROM c WHERE n<3) SELECT n FROM c")]
    public async Task UnsafePlansAreNotOffered(string sql)
    {
        var report = await Analyse(sql);
        Assert.Null(report.Materialisation);
        Assert.Null(report.RewrittenSql);
    }

    [Fact]
    public void KeysUseDeclaredWidthInsteadOfSampleWidth()
    {
        BlockColumn[] columns = [new("Label", "varchar", 8, true, []) { MaxBytes = 901 },
            new("Id", "int", 4, false, []), new("Notes", "nvarchar(max)", 5, false, [])];
        Assert.Equal(["Id"], TempIndexUsage.Eligible(columns, ["Label", "Id", "id", "Notes"], StringComparer.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task ComparisonRejectsStalePlansAndRawMultiStatementScripts()
    {
        var sql = "SELECT d.Id FROM (SELECT Id FROM Teams) d";
        var plan = Plan(await Analyse(sql));
        var service = new SqlQueryComparisonService();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.CompareMaterialisedAsync(new("unused"), "unused", "SELECT 1", plan, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.CompareAsync(new("unused"), "unused", sql, plan.Sql, default));
    }

    [Fact]
    public void BatchTimingsIncludeAllStatements()
    {
        var stats = new ExecutionStatistics();
        stats.Record(3612, "CPU time = 10 ms, elapsed time = 14 ms.");
        stats.Record(3612, "CPU time = 2 ms, elapsed time = 3 ms.");
        var result = stats.Finish(5);
        Assert.Equal(12, result.CpuMilliseconds);
        Assert.Equal(17, result.ElapsedMilliseconds);
    }

    [LocalDbFact]
    public async Task ActualScriptsPreserveResultsAndDropAllTables()
    {
        var server = new ServerConnection(@"(localdb)\MSSQLLocalDB") { SampleIndexSizes = false };
        var table = "dbo.Stage" + Guid.NewGuid().ToString("N");
        await using var connection = await SqlDatabaseBrowser.Factory(server, "tempdb").OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"CREATE TABLE {table}(Id int, Team int NULL);";
        await command.ExecuteNonQueryAsync();
        try
        {
            command.CommandText = $"INSERT {table} VALUES (1,1),(1,1),(2,NULL),(3,2),(4,1)";
            await command.ExecuteNonQueryAsync();
            var service = new DependencyService(new SqlDatabaseBrowser(), new ScriptDomQueryParser(), new ScriptDomDependencyAnalyser());
            foreach (var sql in new[]
            {
                $"WITH c(k, v) AS (SELECT Id, Team FROM {table}) SELECT a.k,b.v FROM c a JOIN c b ON a.k=b.v",
                $"SELECT p.Team,x.Id FROM {table} p CROSS APPLY (SELECT t.Id FROM {table} t WHERE p.Id=t.Team AND t.Id>1) x",
                $"SELECT d.Team,d.n FROM (SELECT Team,COUNT(*) AS n FROM {table} GROUP BY Team) d WHERE d.Team=1",
                $"SELECT Id FROM {table} WHERE Id IN (SELECT Team FROM {table})",
                $"SELECT (SELECT MAX(Team) FROM {table}) AS m, Team FROM {table} WHERE EXISTS(SELECT 1 FROM {table})",
                $"WITH c AS (SELECT Team FROM {table}) SELECT d.Team FROM (SELECT Team FROM c) d",
                $"WITH a AS (SELECT Id,Team FROM {table}), b AS (SELECT Team, COUNT(*) n FROM a GROUP BY Team) SELECT n FROM b WHERE b.Team=1"
            })
            {
                var report = await service.AnalyseAsync(server, "tempdb", sql, default);
                var blocks = report.Analysis!.Query.Blocks;
                var plan = Plan(blocks);
                var expected = await Execute(sql);
                Assert.Equal(expected, await Execute(plan.Sql));
                foreach (var strategy in blocks.Blocks.SelectMany(b => b.Strategies))
                {
                    Assert.True(strategy.Available, strategy.Explanation);
                    Assert.Equal(expected, await Execute(strategy.Sql));
                }
                foreach (var combined in blocks.Search.Plans)
                    Assert.Equal(expected, await Execute(combined.Estimate.Sql));
                if (sql.Contains("APPLY")) Assert.Equal(expected, await Execute(blocks.RewrittenSql!));
                foreach (var step in plan.Steps)
                {
                    command.CommandText = $"SELECT OBJECT_ID('tempdb..{step.Table}')";
                    Assert.Equal(DBNull.Value, await command.ExecuteScalarAsync());
                }
                var result = await new SqlQueryComparisonService().CompareMaterialisedAsync(server, "tempdb", sql, plan, default);
                Assert.Equal(expected.Length, result.Optimised.Rows);
                Assert.Equal(result.Original.Rows, result.Optimised.Rows);
            }
        }
        finally
        {
            command.CommandText = $"DROP TABLE {table}";
            await command.ExecuteNonQueryAsync();
        }

        async Task<string[]> Execute(string sql)
        {
            command.CommandText = sql;
            await using var reader = await command.ExecuteReaderAsync();
            var values = new List<string>();
            while (await reader.ReadAsync())
                values.Add(string.Join("|", Enumerable.Range(0, reader.FieldCount)
                    .Select(i => reader.GetName(i) + "=" + (reader.IsDBNull(i) ? "NULL" : reader.GetValue(i)))));
            Assert.NotEmpty(values);
            while (await reader.NextResultAsync()) { }
            return values.Order().ToArray();
        }
    }
}
