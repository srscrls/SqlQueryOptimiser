using SqlQueryOptimiser.Core;
using SqlQueryOptimiser.Core.Analysis;
using SqlQueryOptimiser.Infrastructure;
using SqlQueryOptimiser.ViewModels;

namespace SqlQueryOptimiser.Tests;

public class HashPlanTests : IObjectCatalog
{
    private const string Sql = """
        SELECT t.TradeDayRef, a.CompanyRef FROM AccountTransaction t
        JOIN Account a ON t.AccountRef = a.AccountRef
        JOIN UserAccountRefs u ON a.AccountRef = u.AccountRef
        """;

    public Task<ObjectMetadata?> FindAsync(ObjectName name, CancellationToken cancellationToken = default)
    {
        var (rows, leaves, column) = name.Name switch
        {
            "Account" => (19246, 45, "CompanyRef"),
            "AccountTransaction" => (82317, 564, "TradeDayRef"),
            _ => (68, 1, "Notes")
        };
        var index = new IndexMetadata("IX_" + name.Name, "NONCLUSTERED", name.Name != "AccountTransaction",
            [new("AccountRef")], [column], null, false, rows, null, leaves, 3, name.Name == "AccountTransaction" ? 16 : 1);
        return Task.FromResult<ObjectMetadata?>(new(name, ObjectKind.Table,
            [new("AccountRef", "int", false), new(column, "varchar(80)", false) { MaxBytes = 80 }],
            [index], null, rows));
    }

    private async Task<FilterCostsViewModel> Plan(string sql)
    {
        var parsed = new ScriptDomQueryParser().Parse(sql);
        var expanded = await new ScriptDomQueryExpander(this).ExpandAsync(parsed.Query!);
        var analysis = new ScriptDomDependencyAnalyser().Analyse(expanded);
        Assert.Empty(analysis.Diagnostics);
        var vm = new FilterCostsViewModel();
        vm.Load(new(analysis, []));
        return vm;
    }

    [Fact]
    public async Task SmallerBuildWinsEqualPagesAndLoopsCountEveryProbe()
    {
        var vm = await Plan(Sql);
        var plan = vm.Plan;
        Assert.Equal(["UserAccountRefs u", "Account a", "AccountTransaction t"], plan.Steps.Select(s => s.Table));
        Assert.Equal(250, plan.Pages, 5);
        Assert.Equal(new HashBuild(68, 4), plan.Steps[1].Build);
        Assert.Equal((8192 + 68 * 28) / 1024d, plan.PeakHashKiB);
        Assert.Null(plan.Steps[2].Build);
        Assert.Equal(68 * 16, plan.Steps[2].RowsRead, 5);
        Assert.Equal(68 + 19246 + 68 * 16, plan.RowsRead, 5);
        Assert.Contains("Hash build", new StatisticsViewModel(vm.PlanRows[1].Statistics!).RowCalculation);
        Assert.Contains("204", new StatisticsViewModel(vm.PlanRows[2].Statistics!).PageCalculation);
    }

    [Fact]
    public async Task SmallerPayloadBreaksEqualCardinalityTie()
    {
        var vm = await Plan("SELECT a.CompanyRef FROM Account a JOIN Account b ON a.AccountRef=b.AccountRef");
        Assert.Equal("Account b", vm.Plan.Steps[0].Table);
        Assert.Equal(4, vm.Plan.Steps[1].Build!.PayloadBytes);
    }

    [Fact]
    public async Task OuterJoinKeepsPreservedSideEvenWhenItIsLarger()
    {
        var vm = await Plan("SELECT a.CompanyRef FROM Account a LEFT JOIN UserAccountRefs u ON a.AccountRef=u.AccountRef");
        Assert.Equal("Account a", vm.Plan.Steps[0].Table);
        Assert.Equal(new HashBuild(19246, 84), vm.Plan.Steps[1].Build);
    }

    [Fact]
    public async Task SingleFilteredRowUsesLoopOnTiedPages()
    {
        var vm = await Plan("SELECT a.CompanyRef FROM Account a JOIN UserAccountRefs u ON a.AccountRef=u.AccountRef WHERE a.AccountRef=1");
        Assert.Equal(4, vm.Plan.Pages);
        Assert.Null(vm.Plan.Steps[1].Build);
        Assert.Equal("Account a", vm.Plan.Steps[0].Table);
    }

    [Fact]
    public void EmptyBuildAndFractionalRows()
    {
        Assert.Equal(0, new HashBuild(0, 4).Bytes);
        Assert.Equal(8192 + 2 * 28, new HashBuild(1.01, 4).Bytes);
        Assert.Equal(0, new JoinPlan("", []).PeakHashKiB);
    }
}
