using System.Transactions;
using SqlQueryOptimiser.Core;
using SqlQueryOptimiser.Core.Analysis;
using SqlQueryOptimiser.Infrastructure;
using SqlQueryOptimiser.ViewModels;

namespace SqlQueryOptimiser.Tests;

public class QueryBlockTests : IObjectCatalog
{
    public Task<ObjectMetadata?> FindAsync(ObjectName name, CancellationToken cancellationToken = default) =>
        Task.FromResult<ObjectMetadata?>(new(name, ObjectKind.Table,
            [new("Id", "int", false), new("Team", "int", true),
             new("Label", "varchar(100)", true) { AverageBytes = 8.2 }],
            [new("PK", "CLUSTERED", true, [new("Id")], [], null, false, 1000, null, 20, 2),
             new("IX", "NONCLUSTERED", false, [new("Team")], [], null, false, 1000, null, 4, 2, 10)],
            null, 1000));

    private async Task<DependencyAnalysis> Analyse(string sql)
    {
        var parsed = new ScriptDomQueryParser().Parse(sql);
        Assert.NotNull(parsed.Query);
        var expanded = await new ScriptDomQueryExpander(this).ExpandAsync(parsed.Query);
        return new ScriptDomDependencyAnalyser().Analyse(expanded);
    }

    [Fact]
    public async Task NamedOutputsPreserveLineageAndKeysAcrossNestedScopes()
    {
        var query = (await Analyse("""
            WITH c(k, title) AS (SELECT Id, Label FROM dbo.People)
            SELECT d.* FROM (SELECT k AS person, title FROM c) d
            """)).Query;
        var blocks = query.Blocks.Blocks;
        Assert.Equal(3, blocks.Count);
        Assert.Equal(1, blocks[2].ParentId);
        Assert.Equal(2, blocks[2].Inputs.Single().BlockId);
        Assert.Equal("person", Assert.Single(blocks[0].UniqueKey));
        Assert.Equal("dbo.People.Id", blocks[0].Columns[0].Lineage);
        Assert.Equal(9, blocks[0].Columns[1].Bytes);
        Assert.Equal(24, blocks[0].RowBytes);
        Assert.Equal(4, blocks[0].Pages);
        Assert.Equal(1000, blocks[0].OutputRows);
        Assert.Equal(query.Original.Sql, query.BindingSql ?? query.Original.Sql);
    }

    [Fact]
    public async Task ReusedCteKeepsBothAliasesAndBlocksGlobalPlanning()
    {
        var analysis = await Analyse("WITH c AS (SELECT Id FROM People) SELECT a.Id FROM c a JOIN c b ON a.Id=b.Id");
        var report = analysis.Query.Blocks;
        Assert.Equal(2, report.Blocks[1].References);
        Assert.Equal(["a", "b"], report.Blocks[0].Inputs.Select(i => i.Alias));
        Assert.Equal(1000, report.Blocks[0].OutputRows);
        Assert.Null(report.RewrittenSql);
        Assert.Empty(JoinPlanner.Plan(analysis, new Dictionary<ReferenceId, FilterEstimate>()).Steps);
        Assert.Null(new IndexScenarioOptimiser(new IndexAnalyser()).Evaluate(analysis, []).Pages);
    }

    [Fact]
    public async Task SeparateCteConsumersDoNotCombineConflictingFiltersOnOneScan()
    {
        var result = await Analyse("""
            WITH c AS (SELECT Id, Team FROM People WHERE Id>1)
            SELECT a.Id FROM c a JOIN c b ON a.Team=b.Team WHERE a.Id=2 AND b.Id=3
            """);
        Assert.Contains("Id", Assert.Single(result.Conditions).Sql);
        Assert.DoesNotContain(result.Conditions, c => c.Sql.Contains("a.") || c.Sql.Contains("b."));
    }

    [Fact]
    public async Task NullableSideOfOuterJoinIncludesNonNullableKeys()
    {
        var result = await Analyse("SELECT p.Id, t.Id AS tid FROM People p LEFT JOIN Teams t ON p.Team=t.Id");
        var root = result.Query.Blocks.Blocks[0];
        Assert.False(root.Columns[0].Nullable);
        Assert.True(root.Columns[1].Nullable);
        Assert.Empty(root.UniqueKey);
    }

    [Theory]
    [InlineData("SELECT p.Id FROM People p WHERE EXISTS(SELECT 1 FROM Teams t WHERE t.Team=p.Id)", BlockKind.Exists)]
    [InlineData("SELECT p.Id FROM People p WHERE p.Team IN (SELECT t.Id FROM Teams t WHERE t.Team=p.Id)", BlockKind.In)]
    [InlineData("SELECT x.Id FROM People p CROSS APPLY (SELECT t.Id FROM Teams t WHERE t.Team=p.Id) x", BlockKind.Apply)]
    [InlineData("SELECT (SELECT MAX(t.Id) FROM Teams t WHERE t.Team=p.Id) FROM People p", BlockKind.Scalar)]
    public async Task CorrelationIsScopedAndEstimatedPerInvocation(string sql, BlockKind kind)
    {
        var blocks = (await Analyse(sql)).Query.Blocks;
        var child = blocks.Blocks[1];
        Assert.Equal(kind, child.Kind);
        Assert.Equal("p.Id", Assert.Single(child.OuterColumns));
        Assert.False(blocks.Blocks[0].Correlated);
        Assert.Equal(10, child.FilteredRows);
        Assert.Equal(kind == BlockKind.Scalar ? 1 : 10, child.OutputRows);
        if (kind == BlockKind.Apply) Assert.Contains("INNER JOIN", blocks.RewrittenSql);
        else Assert.Null(blocks.RewrittenSql);
        if (kind == BlockKind.Scalar) Assert.Equal("Teams.Id", blocks.Blocks[0].Columns[0].Lineage);
    }

    [Fact]
    public async Task LocalAliasShadowsOuterAlias()
    {
        var result = await Analyse("SELECT p.Id FROM People p WHERE EXISTS(SELECT 1 FROM Teams p WHERE p.Id=2)");
        var child = result.Query.Blocks.Blocks[1];
        Assert.False(child.Correlated);
        Assert.Equal(1, child.OutputRows);
    }

    [Fact]
    public async Task UnionAllCombinesOriginsAndAddsRows()
    {
        var result = await Analyse("SELECT d.Id FROM (SELECT Id FROM A UNION ALL SELECT Id FROM B) d");
        var root = result.Query.Blocks.Blocks[0];
        Assert.Equal(2000, root.OutputRows);
        Assert.Equal("A.Id, B.Id", root.Columns.Single().Lineage);
        Assert.Empty(root.UniqueKey);
    }

    [Fact]
    public async Task FlattenRemapsCteFromTextOrderToJoinOrder()
    {
        const string sql = """
            WITH c(k) AS (SELECT t.Id FROM Teams t WHERE t.Team=3 OR t.Team=4)
            SELECT c.k FROM People p JOIN c ON p.Team=c.k WHERE p.Id=5
            """;
        var analysis = await Analyse(sql);
        var query = analysis.Query;
        Assert.Equal(sql, query.Original.Sql);
        Assert.False(query.Blocks.HasBoundaries);
        Assert.Equal(["People", "Teams"], query.References.Select(r => r.Name.Name));
        Assert.Equal("c", query.References[1].Alias);
        Assert.Contains("c.Id AS k", query.BindingSql);
        Assert.Contains("c.Team", query.BindingSql);
        Assert.Contains(analysis.Conditions, c => c.Join == JoinKind.Inner && c.Target == query.References[1].Id);
        Assert.Empty(analysis.Diagnostics);
        var vm = new FilterCostsViewModel();
        vm.Load(new(analysis, []));
        Assert.Equal(2, vm.Plan.Steps.Count);
        Assert.NotEmpty(new OptimisedSqlGenerator().Generate(query, vm.Plan).Sql);
    }

    [Fact]
    public async Task CopiesOnlyGroupKeyPredicatesAndKeepsAggregateResidual()
    {
        var query = (await Analyse("""
            SELECT d.n FROM (SELECT Team AS k, COUNT(*) AS n FROM People GROUP BY Team) d
            WHERE d.k=5 AND d.n>1
            """)).Query;
        var block = query.Blocks.Blocks[1];
        Assert.Equal(100, block.OutputRows);
        Assert.Equal("k", Assert.Single(block.UniqueKey));
        Assert.True(query.Blocks.HasBoundaries);
        var preview = new OptimisedSqlGenerator().Generate(query, new("no plan", []));
        Assert.Contains("Team = 5", preview.Sql);
        Assert.Contains("d.k = 5", preview.Sql);
        Assert.Contains("d.n > 1", preview.Sql);
        Assert.Equal(2, preview.Sql.Split("WHERE").Length - 1);
    }

    [Theory]
    [InlineData("SELECT TOP (3) Id FROM People")]
    [InlineData("SELECT DISTINCT Id FROM People")]
    [InlineData("SELECT ROW_NUMBER() OVER (ORDER BY Id) AS Id FROM People")]
    [InlineData("SELECT SUM(Id) AS Id FROM People")]
    [InlineData("SELECT Id FROM People UNION SELECT Id FROM Teams")]
    [InlineData("SELECT Id FROM People GROUP BY ROLLUP(Id)")]
    [InlineData("SELECT Id FROM People WITH (NOLOCK)")]
    public async Task UnsafeBoundariesStayIntact(string inner)
    {
        var result = await Analyse($"SELECT d.Id FROM ({inner}) d WHERE d.Id=1");
        Assert.Null(result.Query.Blocks.RewrittenSql);
        Assert.True(result.Query.Blocks.HasBoundaries);
    }

    [Fact]
    public async Task OuterJoinCannotAbsorbNullableSideFilter()
    {
        var result = await Analyse("SELECT p.Id FROM People p LEFT JOIN (SELECT Id FROM Teams WHERE Team=1) t ON p.Team=t.Id");
        Assert.Null(result.Query.Blocks.RewrittenSql);
    }

    [Fact]
    public async Task ViewModelLoadsSelectsAndClearsBlockDetails()
    {
        var result = await Analyse("SELECT p.Id FROM People p WHERE EXISTS(SELECT 1 FROM Teams t WHERE t.Team=p.Id)");
        var vm = new QueryBlocksViewModel();
        vm.Load(result.Query.Blocks);
        Assert.Equal(BlockKind.Main, vm.Selected!.Kind);
        vm.Selected = vm.Blocks.Last();
        Assert.Contains("p.Id", vm.Details);
        vm.Load(null);
        Assert.Null(vm.Selected);
        Assert.Empty(vm.Blocks);
        Assert.Empty(vm.Details);
        Assert.Empty(vm.Preview);
    }

    [Fact]
    public void EstimatesPreserveUnknownsAndRespectPageBoundaries()
    {
        Assert.Null(BlockEstimates.Pages(1, null));
        Assert.Null(BlockEstimates.Pages(1, 8061));
        Assert.Equal(0, BlockEstimates.Pages(0, null));
        Assert.Equal(2, BlockEstimates.Pages(3, 4046));
        Assert.Null(BlockEstimates.Groups(10, [2, null]));
        Assert.Equal(10, BlockEstimates.Groups(10, [3, 5]));
    }
}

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
