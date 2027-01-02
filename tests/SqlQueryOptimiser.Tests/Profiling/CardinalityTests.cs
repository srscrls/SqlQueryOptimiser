using System.Data.Common;
using SqlQueryOptimiser.Core;
using SqlQueryOptimiser.Core.Analysis;
using SqlQueryOptimiser.Infrastructure;
using SqlQueryOptimiser.ViewModels;

namespace SqlQueryOptimiser.Tests;

public class CardinalityTests : IObjectCatalog, IDbConnectionFactory
{
    public Task<DbConnection> OpenAsync(CancellationToken cancellationToken = default) =>
        throw new InvalidOperationException("This test must not contact SQL Server.");

    public Task<ObjectMetadata?> FindAsync(ObjectName name, CancellationToken cancellationToken = default) =>
        Task.FromResult<ObjectMetadata?>(new(name with { Schema = "dbo" }, ObjectKind.Table,
            [new("Id", "int", false), new("ParentId", "int", true), new("Label", "varchar(50)", true)],
            [new("PK","CLUSTERED",true,[new("Id")],[],null,false,1000,null,100,2,1),
             new("IX","NONCLUSTERED",false,[new("ParentId")],[],null,false,1000,null,10,2,10)], null, 1000)
        { HasSecurityPolicy = name.Name == "Secured" });

    private async Task<DependencyAnalysis> Analyse(string sql)
    {
        var parsed = new ScriptDomQueryParser().Parse(sql);
        var expanded = await new ScriptDomQueryExpander(this).ExpandAsync(parsed.Query!);
        return new ScriptDomDependencyAnalyser().Analyse(expanded);
    }

    [Fact]
    public async Task EstimateOnlyIncludesAtomicAndCombinedCountsWithoutDatabaseAccess()
    {
        var a = await Analyse("SELECT 1/0 FROM T t WHERE t.ParentId=5 AND t.Id=8");
        var report = await new SqlCardinalityProfiler(this).ProfileAsync(a, ProfilingPolicy.EstimatesOnly);
        Assert.Empty(report.Diagnostics);
        Assert.Equal(["Predicate", "Predicate", "Filter"], report.Stages.Select(s => s.Operation));
        Assert.Equal(1, Assert.Single(report.Counts).EstimatedRows);
        Assert.Equal(10, report.Stages[0].Estimated);
        Assert.Equal(1, report.Stages[1].Estimated);
        Assert.All(report.Stages, s =>
        {
            Assert.Null(s.Actual);
            Assert.StartsWith("SELECT COUNT_BIG(*)", s.CountSql);
            Assert.DoesNotContain("1/0", s.CountSql);
        });
    }

    [Fact]
    public async Task PrefixCountsUseTheJoinOrderAndGroupBeforeProjection()
    {
        var a = await Analyse("SELECT p.Id,COUNT(*) n FROM T t JOIN T p ON p.Id=t.ParentId WHERE p.Id=5 GROUP BY p.Id");
        var result = CardinalityProbes.Prepare(a);
        Assert.Empty(result.Diagnostics);
        Assert.Equal(2, result.Counts.Count);
        var join = Assert.Single(result.Stages, s => s.Operation == "Inner join");
        Assert.Contains("INNER JOIN", join.CountSql);
        Assert.Contains("[p].[Id] = 5", join.CountSql);
        Assert.DoesNotContain("GROUP BY", join.CountSql);
        var group = result.Stages.Last();
        Assert.Equal("Group by", group.Operation);
        Assert.Equal(1, group.Estimated);
        Assert.Contains("GROUP BY [p].[Id]", group.CountSql);
    }

    [Fact]
    public async Task EscapesStringsAndIdentifiersAndDropsTableHints()
    {
        var a = await Analyse("SELECT t.Id FROM [Ta]]ble] t WITH (NOLOCK) WHERE t.Label=N'Bob''s; --'");
        var stage = Assert.Single(CardinalityProbes.Prepare(a).Stages);
        Assert.Contains("[dbo].[Ta]]ble]", stage.CountSql);
        Assert.Contains("N'Bob''s; --'", stage.CountSql);
        Assert.DoesNotContain("NOLOCK", stage.CountSql);
    }

    [Theory]
    [InlineData("SELECT t.Id FROM Secured t")]
    [InlineData("SELECT t.Id FROM T t WHERE ABS(t.Id)=1")]
    [InlineData("SELECT t.Id FROM T t WHERE t.Id=@unsupplied")]
    [InlineData("SELECT t.Id FROM T t GROUP BY t.Id HAVING COUNT(*)>1")]
    [InlineData("SELECT t.Id FROM T t LEFT JOIN T p ON p.Id=t.ParentId WHERE p.Id IS NULL")]
    public async Task UnsupportedScopesNeverOpenAConnection(string sql)
    {
        var report = await new SqlCardinalityProfiler(this).ProfileAsync(await Analyse(sql), ProfilingPolicy.AllowLiveCounts(100));
        Assert.Empty(report.Stages);
        Assert.NotEmpty(report.Diagnostics);
    }

    [Fact]
    public async Task UnresolvedReferenceBlocksAllCounts()
    {
        var a = await Analyse("SELECT t.Id FROM T t");
        var broken = a with { Query = a.Query with { ResolvedObjects = new Dictionary<ReferenceId, ObjectMetadata>() } };
        var result = await new SqlCardinalityProfiler(this).ProfileAsync(broken, ProfilingPolicy.AllowLiveCounts(1000));
        Assert.Empty(result.Stages);
        Assert.Single(result.Diagnostics);
    }

    [Fact]
    public async Task CancellationPreventsConnection()
    {
        var a = await Analyse("SELECT t.Id FROM T t");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new SqlCardinalityProfiler(this)
            .ProfileAsync(a, ProfilingPolicy.AllowLiveCounts(1000), new CancellationToken(true)));
    }

    [Theory]
    [InlineData(0, 0, "Exact", null)]
    [InlineData(0, 2, "Estimated zero", null)]
    [InlineData(2, 0, "Actual zero", -1d)]
    [InlineData(10, 15, "Underestimated", 0.5)]
    [InlineData(10, 5, "Overestimated", -0.5)]
    public void DifferencesHandleZeroRows(double estimated, long actual, string status, double? error)
    {
        var stage = new CardinalityStage("Filter", "Query", "T", estimated, "", Actual: actual);
        Assert.Equal(status, stage.Assessment);
        Assert.Equal(error, stage.RelativeError);
    }

    [Fact]
    public void ViewModelValidatesLimitAndClearsStaleCounts()
    {
        var vm = new CardinalityViewModel();
        vm.Load(new([], [])
        {
            Stages = [new("Table","Query","T",30,"a",Actual:30),
            new("Inner join","Query","U",20,"b",Actual:40)]
        });
        Assert.Single(vm.Rows);
        Assert.Equal("b", vm.Selected!.CountSql);
        vm.ShowTables = true;
        Assert.Equal(2, vm.Rows.Count);
        vm.Limit = "0";
        Assert.False(vm.CanRun);
        vm.Limit = "3000";
        Assert.True(vm.CanRun);
        Assert.Equal(3000, vm.Policy!.MaxRowsPerTable);
        vm.Load(CardinalityAnalysis.Empty);
        Assert.False(vm.CanRun);
        Assert.Null(vm.Selected);
    }
}
