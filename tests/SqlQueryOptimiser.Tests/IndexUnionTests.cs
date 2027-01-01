using SqlQueryOptimiser.Core;
using SqlQueryOptimiser.Core.Analysis;
using SqlQueryOptimiser.Infrastructure;
using SqlQueryOptimiser.ViewModels;

namespace SqlQueryOptimiser.Tests;

public class IndexUnionTests : IObjectCatalog
{
    private double frequency = 10;
    private bool disableB;

    public Task<ObjectMetadata?> FindAsync(ObjectName name, CancellationToken cancellationToken = default) =>
        Task.FromResult<ObjectMetadata?>(new(name, ObjectKind.Table,
            [new("Id", "int", false), new("A", "int", false), new("B", "int", false), new("Payload", "int", false)],
            [new("PK", "CLUSTERED", true, [new("Id")], [], null, false, 1000, null, 500, 3),
             new("IX_A", "NONCLUSTERED", false, [new("A")], [], null, false, 1000, null, 10, 2, frequency),
             new("IX_B", "NONCLUSTERED", false, [new("B")], [], null, disableB, 1000, null, 10, 2, frequency)],
            null, 1000));

    private async Task<(FilterCostsViewModel Costs, SqlPreview Preview)> Analyse(string sql)
    {
        var parsed = new ScriptDomQueryParser().Parse(sql);
        Assert.Empty(parsed.Diagnostics);
        var query = await new ScriptDomQueryExpander(this).ExpandAsync(parsed.Query!);
        var analysis = new ScriptDomDependencyAnalyser().Analyse(query);
        Assert.Empty(analysis.Diagnostics);
        var costs = new FilterCostsViewModel();
        costs.Load(new(analysis, []));
        return (costs, new OptimisedSqlGenerator().Generate(query, costs.Plan));
    }

    [Fact]
    public async Task CoveringUnionUsesBothIndexesAndChargesEachDescent()
    {
        var (costs, preview) = await Analyse("SELECT Id FROM T WHERE A=3 OR B=7");
        var table = Assert.Single(costs.Tables);
        Assert.Equal("Index union", table.Best!.Operation);
        Assert.Equal(4m, table.Best.Cost.Pages);
        Assert.Equal(2, table.Best.Cost.Probes);
        Assert.Equal(20, table.Estimate.OutputRows);
        Assert.Equal(0, table.Best.Cost.LookupRows);
        Assert.Contains("UNION", preview.Sql);
        Assert.Contains("[IX_A]", preview.Sql);
        Assert.Contains("[IX_B]", preview.Sql);
        Assert.DoesNotContain("UNION ALL", preview.Sql);
        Assert.DoesNotContain("LOOP JOIN", preview.Sql);
    }

    [Fact]
    public async Task LookupIsChargedAfterDeduplicationAndScanCanWin()
    {
        frequency = 100;
        var (costs, preview) = await Analyse("SELECT Payload FROM T WHERE A=3 OR B=7");
        var table = Assert.Single(costs.Tables);
        var union = Assert.Single(table.Paths, p => p.Cost.Union != null);
        Assert.Equal(200, union.Cost.RowsRead);
        Assert.Equal(190, table.Estimate.OutputRows);
        Assert.Equal(190, union.Cost.LookupRows);
        Assert.Equal(574m, union.Cost.Pages);
        Assert.Equal("Scan", table.Best!.Operation);
        Assert.Equal(500m, table.Best.Cost.Pages);
        Assert.Contains("FORCESCAN", preview.Sql);
        Assert.DoesNotContain("UNION", preview.Sql);
    }

    [Fact]
    public async Task RetainsAdditionalFiltersAndOriginalAlias()
    {
        var (costs, preview) = await Analyse("SELECT t.Payload FROM T t WHERE (t.A=3 OR t.B=7) AND t.Id>1");
        Assert.Contains(costs.Tables[0].Paths, p => p.Cost.Union != null);
        Assert.Contains("UNION", preview.Sql);
        Assert.Contains("LOOP JOIN", preview.Sql);
        Assert.Contains("t.Id > 1", preview.Sql);
        Assert.Contains("t.Payload", preview.Sql);
    }

    [Fact]
    public async Task NoUnionIfASeekIsUnavailable()
    {
        disableB = true;
        var (costs, _) = await Analyse("SELECT Id FROM T WHERE A=3 OR B=7");
        Assert.DoesNotContain(costs.Paths, p => p.Cost.Union != null);
    }

    [Theory]
    [InlineData("SELECT Id FROM T WHERE A=3 OR A=7")]
    [InlineData("SELECT Id FROM T WHERE A=3 OR ABS(B)=7")]
    [InlineData("SELECT a.Id FROM T a JOIN T b ON a.Id=b.Id WHERE a.A=3 OR b.B=7")]
    public async Task NeverCombinesUnrelatedOrUnsupportedBranches(string sql)
    {
        var (costs, _) = await Analyse(sql);
        Assert.All(costs.Tables, t => Assert.DoesNotContain(t.Paths, p => p.Cost.Union != null));
    }

    [Fact]
    public async Task GroupedRowsKeepOneSummaryAndOneStepAndChargeLookupOnlyOnce()
    {
        var (costs, _) = await Analyse("SELECT Payload FROM T WHERE A=3 OR B=7");
        var summary = Assert.Single(costs.Tables);
        Assert.Equal("2 indexes", summary.Best!.DisplayIndex);
        Assert.True(costs.Paths[0].IsUnion);
        Assert.Equal(60m, costs.Paths[0].Cost.LookupPages);
        var branches = costs.Paths.Skip(1).Take(2).ToArray();
        Assert.Equal(["IX_A", "IX_B"], branches.Select(b => b.Cost.Index));
        Assert.All(branches, b =>
        {
            Assert.True(b.IsBranch);
            Assert.Equal("Seek", b.Operation);
            Assert.Equal(0m, b.Cost.LookupPages);
        });
        Assert.Single(costs.Plan.Steps);
        Assert.Equal(64d, costs.Plan.Pages);
        Assert.Equal(3, costs.PlanRows.Count);
        Assert.True(costs.PlanRows[0].IsUnion);
        Assert.All(costs.PlanRows.Skip(1), b =>
        {
            Assert.True(b.IsBranch);
            Assert.Null(b.Step);
            Assert.Equal(2d, b.Pages);
        });
        costs.Load(null);
        Assert.Empty(costs.PlanRows);
    }

    [Fact]
    public async Task FilterIndexesShowBranchDetailsForOneCondition()
    {
        var query = new ScriptDomQueryParser().Parse("SELECT Id FROM T WHERE A=3 OR B=7").Query!;
        var expanded = await new ScriptDomQueryExpander(this).ExpandAsync(query);
        var filters = new AccessTabViewModel();
        filters.Load(new(new ScriptDomDependencyAnalyser().Analyse(expanded), []), false);
        Assert.Single(filters.Rows);
        Assert.True(filters.Indexes[0].IsUnion);
        Assert.Equal(20L, filters.Indexes[0].ExpectedRows);
        Assert.Equal(["IX_A", "IX_B"], filters.Indexes.Where(i => i.IsBranch).Select(i => i.Name));
        Assert.All(filters.Indexes.Where(i => i.IsBranch), i => Assert.Equal(10L, i.ExpectedRows));
    }

    [Fact]
    public async Task UnionCanDriveAJoin()
    {
        var (costs, sql) = await Analyse("SELECT a.Id,b.Payload FROM T a JOIN T b ON a.Id=b.Id WHERE a.A=1 OR a.B=2");
        Assert.NotNull(costs.Plan.Steps.First(s => s.Table == "T a").Union);
        Assert.Contains("UNION", sql.Sql);
        Assert.Contains("a.Id = b.Id", sql.Sql);
    }

    [LocalDbFact]
    public async Task GeneratedUnionDeduplicatesTheSameKeyButPreservesEqualValuesOnDifferentRows()
    {
        var name = "UnionTest" + Guid.NewGuid().ToString("N");
        var factory = SqlDatabaseBrowser.Factory(new(@"(localdb)\MSSQLLocalDB"), "tempdb");
        await using var connection = await factory.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = $"""
            CREATE TABLE dbo.[{name}] (Id int NOT NULL, A int, B int, Payload int);
            CREATE UNIQUE CLUSTERED INDEX PK ON dbo.[{name}] (Id);
            CREATE INDEX IX_A ON dbo.[{name}] (A);
            CREATE INDEX IX_B ON dbo.[{name}] (B);
            INSERT dbo.[{name}] VALUES (1,3,7,42),(2,3,NULL,42),(3,NULL,7,43),(4,4,6,44);
            """;
        await cmd.ExecuteNonQueryAsync();
        foreach (var column in new[] { "Id", "Payload" })
        {
            var sql = $"SELECT t.{column} FROM dbo.[{name}] t WHERE t.A=3 OR t.B=7 ORDER BY t.{column}";
            var (_, preview) = await Analyse(sql);
            Assert.Contains("UNION", preview.Sql);
            var original = await Execute(sql);
            Assert.Equal(3, original.Count);
            Assert.Equal(original, await Execute(preview.Sql));
        }

        async Task<List<int>> Execute(string sql)
        {
            cmd.CommandText = sql;
            await using var reader = await cmd.ExecuteReaderAsync();
            var rows = new List<int>();
            while (await reader.ReadAsync()) rows.Add(reader.GetInt32(0));
            return rows;
        }
    }
}
