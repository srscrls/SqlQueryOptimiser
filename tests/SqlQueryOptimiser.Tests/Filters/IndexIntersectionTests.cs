using SqlQueryOptimiser.Core;
using SqlQueryOptimiser.Core.Analysis;
using SqlQueryOptimiser.Infrastructure;
using SqlQueryOptimiser.ViewModels;

namespace SqlQueryOptimiser.Tests;

public class IndexIntersectionTests : IObjectCatalog
{
    private static readonly IndexMetadata Primary = new("PK", "CLUSTERED", true,
        [new("Id")], [], null, false, 1000, null, 100, 3);
    private static readonly IndexMetadata A = new("IX_A", "NONCLUSTERED", false,
        [new("A")], [], null, false, 1000, null, 50, 2, 100);
    private static readonly IndexMetadata B = A with { Name = "IX_B", OrderedKeys = [new("B")],
        AverageRowsPerLeadingValue = 200 };
    private IndexMetadata[] indexes = [Primary, A, B];

    public Task<ObjectMetadata?> FindAsync(ObjectName name, CancellationToken cancellationToken = default) =>
        Task.FromResult<ObjectMetadata?>(new(name, ObjectKind.Table,
            [new("Id", "int", false), new("A", "int", false), new("B", "int", false),
             new("Payload", "int", false)], indexes, null, 1000));

    private async Task<(FilterCostsViewModel Costs, SqlPreview Preview)> Analyse(string sql)
    {
        var parsed = new ScriptDomQueryParser().Parse(sql);
        Assert.Empty(parsed.Diagnostics);
        var expanded = await new ScriptDomQueryExpander(this).ExpandAsync(parsed.Query!);
        var analysis = new ScriptDomDependencyAnalyser().Analyse(expanded);
        Assert.Empty(analysis.Diagnostics);
        var vm = new FilterCostsViewModel();
        vm.Load(new(analysis, []));
        return (vm, new OptimisedSqlGenerator().Generate(expanded, vm.Plan));
    }

    [Fact]
    public async Task GroupedIntersectionPaysOnlyForSurvivingLookups()
    {
        var (vm, preview) = await Analyse("SELECT Payload FROM T WITH (INDEX (PK), FORCESCAN) WHERE B=2 AND A=1");
        var best = vm.Selected!.Best!;
        Assert.Equal("Index intersection + Key lookup", best.Operation);
        Assert.Equal(20, best.Cost.Intersection!.MatchingRows);
        Assert.Equal(300, best.Cost.RowsRead);
        Assert.Equal(60m, best.Cost.LookupPages);
        Assert.Equal(77d, vm.Plan.Pages);
        Assert.Single(vm.Plan.Steps);
        Assert.True(vm.PlanRows[0].IsGroup);
        Assert.Equal(["IX_A", "IX_B"], vm.PlanRows.Skip(1).Select(r => r.DisplayIndex!.TrimStart(' ', '↳')));
        Assert.All(vm.Paths.Where(p => p.IsBranch), p => Assert.Equal(0m, p.Cost.LookupPages));
        Assert.Contains("INDEX ([IX_A], [IX_B])", preview.Sql);
        Assert.DoesNotContain("FORCESCAN", preview.Sql);
        Assert.DoesNotContain("FORCESEEK", preview.Sql);
        Assert.Contains("B = 2", preview.Sql);
        Assert.Contains("AND A = 1", preview.Sql);
    }

    [Fact]
    public async Task CombinedLeafColumnsCoverProjectionAndClusteredKey()
    {
        indexes = [Primary, A with { IncludedColumns = ["Payload"] }, B];
        var (vm, _) = await Analyse("SELECT Id, Payload, B FROM T WHERE A=1 AND B=2");
        var best = vm.Selected!.Best!;
        Assert.Equal("Index intersection", best.Operation);
        Assert.Equal(0, best.Cost.LookupRows);
        Assert.Equal(17m, best.Cost.Pages);
    }

    [Fact]
    public async Task ThirdFilterMissingFromBothLeavesCannotReduceLookups()
    {
        indexes = [Primary, A, B, A with { Name = "IX_Payload", OrderedKeys = [new("Payload")] }];
        var (vm, _) = await Analyse("SELECT Id FROM T WHERE A=1 AND B=2 AND Payload=3");
        var pair = vm.Paths.Single(p => p.Cost.Index == "IX_A ∩ IX_B");
        Assert.Equal(2, vm.Selected!.Estimate.OutputRows);
        Assert.Equal(20, pair.MatchedRows);
        Assert.Equal(20, pair.Cost.LookupRows);
        Assert.Equal(77m, pair.Cost.Pages);
    }

    [Fact]
    public async Task VerySelectiveSingleSeekBeatsSecondDescent()
    {
        indexes = [Primary, A with { AverageRowsPerLeadingValue = 1 }, B];
        var (vm, sql) = await Analyse("SELECT Payload FROM T WHERE A=1 AND B=2");
        Assert.Equal("IX_A", vm.Selected!.Best!.Cost.Index);
        Assert.Equal(5m, vm.Selected.Best.Cost.Pages);
        Assert.Contains("FORCESEEK", sql.Sql);
        Assert.DoesNotContain(vm.Paths, p => p.Cost.Intersection != null);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CoveringSeekUsesResidualWithoutIntersection(bool bothCover)
    {
        indexes = [Primary, A with { IncludedColumns = ["B"] }, bothCover ? B with { IncludedColumns = ["A"] } : B];
        var (vm, sql) = await Analyse("SELECT Id FROM T WHERE A=1 AND B=2");
        Assert.DoesNotContain(vm.Paths, p => p.IsGroup);
        Assert.Equal("IX_A", vm.Selected!.Best!.Cost.Index);
        Assert.Equal(6m, vm.Selected.Best.Cost.Pages);
        Assert.Contains("FORCESEEK", sql.Sql);
        Assert.Contains("B = 2", sql.Sql);
    }

    [Fact]
    public async Task ResidualBeforeLookupMakesSecondSeekRedundant()
    {
        indexes = [Primary, A with { IncludedColumns = ["B"] }, B];
        var (vm, _) = await Analyse("SELECT Payload FROM T WHERE A=1 AND B=2");
        Assert.DoesNotContain(vm.Paths, p => p.IsGroup);
        Assert.Equal(66m, vm.Selected!.Best!.Cost.Pages);
    }

    [Fact]
    public async Task ScanWinsForBroadFilters()
    {
        indexes = [Primary, A with { AverageRowsPerLeadingValue = 800 }, B];
        var (vm, sql) = await Analyse("SELECT Payload FROM T WHERE A=1 AND B=2");
        Assert.Equal("PK", vm.Selected!.Best!.Cost.Index);
        Assert.Equal(100m, vm.Selected.Best.Cost.Pages);
        Assert.Contains("FORCESCAN", sql.Sql);
        Assert.Equal(532m, vm.Paths.Single(p => p.IsGroup).Cost.Pages);
    }

    [Theory]
    [InlineData("SELECT Payload FROM T WHERE A=1 OR B=2")]
    [InlineData("SELECT Payload FROM T WHERE A=1 AND ABS(B)=2")]
    [InlineData("SELECT x.Payload FROM T x JOIN T y ON x.Id=y.Id WHERE x.A=1 AND y.B=2")]
    public async Task DoesNotIntersectUnrelatedPredicates(string sql)
    {
        var (vm, _) = await Analyse(sql);
        Assert.All(vm.Tables, t => Assert.DoesNotContain(t.Paths, p => p.Cost.Intersection != null));
    }

    [Fact]
    public async Task MissingStatisticsAndIneligibleIndexesAreSkipped()
    {
        indexes = [Primary, A, A with { Name = "AlsoA" }, B with { AverageRowsPerLeadingValue = null },
            B with { Name = "Off", IsDisabled = true }, B with { Name = "Partial", FilterPredicate = "B>0" }];
        var (vm, _) = await Analyse("SELECT Payload FROM T WHERE A=1 AND B=2");
        Assert.DoesNotContain(vm.Paths, p => p.IsGroup);
    }

    [Fact]
    public async Task IntersectionDrivesJoinAndKeepsTheOriginalConditions()
    {
        var (vm, sql) = await Analyse("SELECT x.Id,y.Payload FROM T x JOIN T y ON x.Id=y.Id WHERE x.A=1 AND x.B=2");
        Assert.Equal("T x", vm.Plan.Steps[0].Table);
        Assert.NotNull(vm.Plan.Steps[0].Intersection);
        Assert.Contains("INDEX ([IX_A], [IX_B])", sql.Sql);
        Assert.Contains("ON x.Id = y.Id", sql.Sql);
    }

    [LocalDbFact]
    public async Task SqlServerExecutesTheHintedIntersectionAndPreservesMatches()
    {
        var name = "Intersection" + Guid.NewGuid().ToString("N");
        var factory = SqlDatabaseBrowser.Factory(new(@"(localdb)\MSSQLLocalDB"), "tempdb");
        await using var connection = await factory.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"""
            CREATE TABLE dbo.[{name}] (Id int PRIMARY KEY, A int, B int, Payload int);
            CREATE INDEX IX_A ON dbo.[{name}] (A);
            CREATE INDEX IX_B ON dbo.[{name}] (B);
            INSERT dbo.[{name}] VALUES (1,1,2,42),(2,1,2,42),(3,1,NULL,43),(4,4,2,44);
            """;
        await command.ExecuteNonQueryAsync();
        var query = $"SELECT t.Payload FROM dbo.[{name}] t WHERE t.A=1 AND t.B=2";
        var (_, preview) = await Analyse(query);
        Assert.Contains("INDEX ([IX_A], [IX_B])", preview.Sql);
        foreach (var sql in new[] { query, preview.Sql })
        {
            command.CommandText = sql;
            await using var reader = await command.ExecuteReaderAsync();
            var values = new List<int>();
            while (await reader.ReadAsync()) values.Add(reader.GetInt32(0));
            Assert.Equal([42, 42], values);
        }
    }
}
