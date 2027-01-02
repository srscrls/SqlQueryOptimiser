using SqlQueryOptimiser.Core;
using SqlQueryOptimiser.Core.Analysis;
using SqlQueryOptimiser.Infrastructure;
using SqlQueryOptimiser.ViewModels;

namespace SqlQueryOptimiser.Tests;

public class AccessTabTests : IObjectCatalog
{
    public Task<ObjectMetadata?> FindAsync(ObjectName name, CancellationToken cancellationToken = default)
    {
        IndexMetadata Index(string suffix, long pages, bool cover) =>
            new(name.Name + suffix, "NONCLUSTERED", false, [new("Code")],
                cover ? ["Notes"] : [], null, false, 100, null, pages, 2, 10);
        return Task.FromResult<ObjectMetadata?>(new(name, ObjectKind.Table,
            [new("Id", "int", false), new("Code", "int", false), new("Notes", "varchar(30)", true)],
            [Index("Wide", 9, true), Index("Small", 4, true), Index("Lookup", 2, false),
             new("PK", "CLUSTERED", true, [new("Id")], [], null, false, 100, null, 20, 2),
             new("Other", "NONCLUSTERED", false, [new("Notes")], [], null, false, 100, null, 3, 2),
             Index("Disabled", 1, true) with { IsDisabled = true }], null, 100));
    }

    private async Task<AccessTabViewModel> Load(string sql, bool joins = false)
    {
        var tab = new AccessTabViewModel();
        tab.Load(await Analyse(sql), joins);
        return tab;
    }

    private async Task<DependencyReport> Analyse(string sql)
    {
        var parsed = new ScriptDomQueryParser().Parse(sql);
        Assert.Empty(parsed.Diagnostics);
        var expanded = await new ScriptDomQueryExpander(this).ExpandAsync(parsed.Query!);
        Assert.Empty(expanded.Diagnostics);
        var analysis = new ScriptDomDependencyAnalyser().Analyse(expanded);
        Assert.Empty(analysis.Diagnostics);
        return new DependencyReport(analysis, []);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShallowerSeekBeatsSmallerIndex(bool joins)
    {
        var report = await Analyse(joins
            ? "SELECT a.Notes FROM Orders a JOIN Buyers b ON a.Code=b.Id"
            : "SELECT Notes FROM Orders WHERE Code=1");
        var analysis = report.Analysis!;
        var query = analysis.Query;
        var tables = query.ResolvedObjects.ToDictionary(k => k.Key, v => v.Value);
        var orders = tables[new(1)];
        tables[new(1)] = orders with
        {
            Indexes = orders.Indexes.Select(i => i.Name == "OrdersSmall" ? i with { Depth = 4 } : i).ToArray()
        };
        var tab = new AccessTabViewModel();
        tab.Load(new(analysis with { Query = query with { ResolvedObjects = tables } }, []), joins);
        tab.Selected = tab.Rows.Single(r => r.Table.Contains("Orders"));
        Assert.Equal(["OrdersWide", "OrdersSmall", "OrdersLookup"], tab.Indexes.Take(3).Select(i => i.Name));
        Assert.Equal([2d, 4d, 22d], tab.Indexes.Take(3).Select(i => i.EstimatedPages!.Value));
    }

    [Fact]
    public async Task SparseTargetDistinguishesJoinOutputFromProbeWork()
    {
        var report = await Analyse("SELECT a.Id,b.Notes FROM Orders a JOIN Buyers b ON a.Id=b.Code");
        var query = report.Analysis!.Query;
        var tables = query.ResolvedObjects.ToDictionary(k => k.Key, v => v.Value);
        tables[new(1)] = tables[new(1)] with { ApproximateTableRows = 4886 };
        var target = tables[new(2)];
        tables[new(2)] = target with
        {
            ApproximateTableRows = 2513,
            Indexes = target.Indexes.Select(i => i with
            {
                ApproximateRows = 2513, AverageRowsPerLeadingValue = 2490d / 2086
            }).ToArray()
        };
        var tab = new AccessTabViewModel();
        tab.Load(report with { Analysis = report.Analysis with { Query = query with { ResolvedObjects = tables } } }, true);
        Assert.Equal(0.51, tab.Selected!.RowsPerSource!.Value, 2);
        Assert.Equal(1.19, tab.Indexes.First().ProbeRows!.Value, 2);
        Assert.Equal(2513d, tab.Indexes.Single(i => i.Name == "PK").ProbeRows);
    }

    [Fact]
    public async Task IndexProbeShowsTargetFrequencyOrFullScanInsteadOfDomainAverage()
    {
        var tab = await Load("SELECT a.Id,b.Notes FROM Orders a JOIN Buyers b ON a.Id=b.Code", true);
        Assert.Equal(1d, tab.Selected!.RowsPerSource);
        Assert.Equal(10d, tab.Indexes.Single(i => i.Name == "BuyersSmall").ProbeRows);
        Assert.Equal(100d, tab.Indexes.Single(i => i.Name == "PK").ProbeRows);
        tab.Selected = tab.Rows[1];
        Assert.Equal(1d, tab.Indexes.Single(i => i.Name == "PK").ProbeRows);
    }

    [Fact]
    public async Task SmallFilteredInputDrivesIndexedLoopsEvenWhenWrittenLast()
    {
        var vm = new FilterCostsViewModel();
        vm.Load(await Analyse("SELECT a.Notes,b.Notes FROM Orders a JOIN Buyers b ON a.Id=b.Id WHERE b.Id=3"));
        var plan = vm.Plan;
        Assert.Equal("Buyers b", plan.Steps[0].Table);
        Assert.Equal("Nested loops", plan.Steps[1].Algorithm);
        Assert.Equal(2d, plan.Steps[1].LoopPages);
        // The three-page Notes index also carries the clustered Id.
        Assert.Equal(3d, plan.Steps[1].HashPages);
        Assert.Equal(4d, plan.Pages);
        vm.Load(null);
        Assert.Empty(vm.Plan.Steps);
    }

    [Fact]
    public async Task LargeInputFavoursHashAndProcessesEveryReferenceOnce()
    {
        var vm = new FilterCostsViewModel();
        vm.Load(await Analyse("SELECT a.Notes,b.Notes,c.Notes FROM Orders a JOIN Buyers b ON a.Id=b.Id JOIN Orders c ON b.Id=c.Id"));
        Assert.Equal(3, vm.Plan.Steps.Select(s => s.Table).Distinct().Count());
        Assert.All(vm.Plan.Steps.Skip(1), s => Assert.Equal("Hash join", s.Algorithm));
        Assert.All(vm.Plan.Steps, step => Assert.Equal("Other", step.Index));
        Assert.Equal(9d, vm.Plan.Pages);
    }

    [Fact]
    public async Task LiteralOnDriverUsesMatchingTargetHistogramStep()
    {
        var report = await Analyse("SELECT a.Notes,b.Notes FROM Orders a JOIN Buyers b ON a.Id=b.Code WHERE a.Id=3");
        var query = report.Analysis!.Query;
        var tables = query.ResolvedObjects.ToDictionary(k => k.Key, v => v.Value);
        var target = tables[new(2)];
        tables[new(2)] = target with { Indexes = target.Indexes.Select(i => i.OrderedKeys[0].Column == "Code"
            ? i with { Histogram = [new(3, 7, 0, 0, 0)] } : i).ToArray() };
        var vm = new FilterCostsViewModel();
        vm.Load(report with { Analysis = report.Analysis with { Query = query with { ResolvedObjects = tables } } });
        Assert.Equal(7d, vm.Plan.Steps.Last().OutputRows, 5);
        var details = new StatisticsViewModel(vm.PlanRows.Last().Statistics!);
        Assert.Contains("per probe   7", details.RowCalculation);
        Assert.Contains("literal 3", details.RowCalculation);
    }

    [Fact]
    public async Task PreservesRightJoinAndDeclinesUnsafeOuterReordering()
    {
        var vm = new FilterCostsViewModel();
        vm.Load(await Analyse("SELECT a.Id FROM Orders a RIGHT JOIN Buyers b ON a.Id=b.Id"));
        Assert.Equal("Buyers b", vm.Plan.Steps.First().Table);
        vm.Load(await Analyse("SELECT a.Id FROM Orders a LEFT JOIN Buyers b ON a.Id=b.Id JOIN Orders c ON b.Id=c.Id"));
        Assert.Empty(vm.Plan.Steps);
        Assert.Contains("outer", vm.Plan.Summary);
    }

    [Fact]
    public async Task JoinFanoutUsesBothDomainsAndPreservesOuterRows()
    {
        var tab = await Load("SELECT a.Id FROM Orders a JOIN Orders b ON a.Code=b.Id", true);
        Assert.Equal(1d, tab.Rows[0].RowsPerSource);
        Assert.Equal(1d, tab.Rows[1].RowsPerSource);
        var average = await Load("SELECT a.Id FROM Orders a JOIN Orders b ON a.Code=b.Code", true);
        Assert.All(average.Rows, row => Assert.Equal(10d, row.RowsPerSource));
        var unknown = await Load("SELECT a.Id FROM Orders a JOIN Orders b ON a.Notes=b.Notes", true);
        Assert.All(unknown.Rows, row => Assert.Null(row.RowsPerSource));
        var report = await Analyse("SELECT a.Id FROM Orders a LEFT JOIN Orders b ON b.Id=a.Id");
        var query = report.Analysis!.Query;
        var join = Assert.Single(report.Analysis.Conditions);
        var tables = query.ResolvedObjects.ToDictionary(k => k.Key, v => v.Value);
        tables[join.Target] = tables[join.Target] with { ApproximateTableRows = 25 };
        query = query with { ResolvedObjects = tables };
        Assert.Equal(1d, JoinEstimator.RowsPerSource(query, join));
        Assert.Equal(0.25, JoinEstimator.RowsPerSource(query, join with { Join = JoinKind.Inner }));
        tables[join.Target] = tables[join.Target] with { ApproximateTableRows = 0 };
        Assert.Equal(1d, JoinEstimator.RowsPerSource(query, join));
        Assert.Equal(0d, JoinEstimator.RowsPerSource(query, join with { Join = JoinKind.Inner }));
    }

    [Fact]
    public async Task CostsKeepAliasesSeparateExcludeJoinKeysAndResetSelection()
    {
        var vm = new FilterCostsViewModel();
        vm.Load(await Analyse("SELECT a.Notes,b.Notes FROM Orders a JOIN Orders b ON a.Id=b.Id WHERE a.Code=3 AND b.Id=4"));
        Assert.Equal(2, vm.Tables.Count);
        Assert.Equal(10L, vm.Selected!.Estimate.OutputRows);
        Assert.Equal("OrdersSmall", vm.Selected.Best!.Cost.Index);
        Assert.Equal(2m, vm.Selected.Best.Cost.Pages);
        Assert.DoesNotContain(vm.Paths, p => !p.Cost.Seek && p.Cost.Lookup);
        vm.ShowScanLookups = true;
        Assert.Contains(vm.Paths, p => !p.Cost.Seek && p.Cost.Lookup);
        vm.Selected = vm.Tables[1];
        Assert.Equal(1L, vm.Selected.Estimate.OutputRows);
        Assert.Equal("PK", vm.Selected.Best!.Cost.Index);
        vm.Load(null);
        Assert.Empty(vm.Paths);
        Assert.Null(vm.Selected);
    }

    [Fact]
    public async Task ConditionsRankIndependentlyAndUseWholeQueryCoverage()
    {
        var tab = await Load("SELECT Notes FROM Orders WHERE ABS(Code)=4 AND Code=3 AND Id=2");
        Assert.Equal(new long?[] { 1, 10, null }, tab.Rows.Select(r => r.EstimatedRows));
        Assert.Equal("Orders · #1", tab.Selected!.Table);
        Assert.Equal("Id=2", tab.Selected!.Sql);
        Assert.Equal("PK", tab.Indexes[0].Name);
        tab.Selected = tab.Rows[1];
        Assert.Equal(0.1, tab.Selected.Fraction);
        Assert.Equal(["OrdersSmall", "OrdersWide", "OrdersLookup", "PK"], tab.Indexes.Select(i => i.Name));
        Assert.Equal(["Seek", "Seek", "Seek + Key lookup", "Scan"], tab.Indexes.Select(i => i.State));
        tab.ShowAllIndexes = true;
        Assert.Contains(tab.Indexes, i => i.State == "Scan + Key lookup");
        Assert.Contains(tab.Indexes, i => i.DisplayState == "Disabled");
        tab.Selected = tab.Rows[2];
        Assert.Equal("No", tab.Selected.Seek);
        tab.Load(null, false);
        Assert.Empty(tab.Indexes);
        Assert.Null(tab.Selected);
    }

    [Fact]
    public async Task KeepsBetweenAndOrIntact()
    {
        var tab = await Load("SELECT Id FROM Orders WHERE Code BETWEEN 1 AND 3 AND (Id=1 OR Id=2)");
        Assert.Equal(2, tab.Rows.Count);
        Assert.Contains(tab.Rows, r => r.Sql.Contains("BETWEEN 1 AND 3"));
        Assert.Contains(tab.Rows, r => r.Sql.Contains("OR") && r.Seek == "Yes" && r.EstimatedRows == 2);
    }

    [Theory]
    [InlineData("LEFT", "a", "b")]
    [InlineData("RIGHT", "b", "a")]
    public async Task OuterJoinStartsAtPreservedAlias(string kind, string from, string to)
    {
        var tab = await Load($"SELECT a.Id,b.Id FROM Orders a {kind} JOIN Orders b ON b.Code=a.Code", true);
        var row = Assert.Single(tab.Rows);
        Assert.Equal(kind, row.Join);
        Assert.Contains($" {from} ·", row.Source);
        Assert.Contains($" {to} ·", row.Target);
        Assert.Equal("Conditional", tab.Indexes[0].Seek);
    }

    [Fact]
    public async Task JoinIndexesDefaultToUsablePathsAndCanShowTheEntireCatalog()
    {
        var tab = await Load("SELECT a.Notes,b.Notes FROM Orders a JOIN Buyers b ON a.Code=b.Code", true);
        Assert.Equal(["BuyersSmall", "BuyersWide", "BuyersLookup", "PK"], tab.Indexes.Select(i => i.Name));
        tab.ShowAllIndexes = true;
        Assert.Equal(6, tab.Indexes.Count);
        Assert.Contains(tab.Indexes, i => i.State == "Scan + Key lookup");
        Assert.Contains(tab.Indexes, i => i.DisplayState == "Disabled");
        tab.Selected = tab.Rows[1];
        Assert.Equal(6, tab.Indexes.Count);
        tab.ShowAllIndexes = false;
        Assert.Equal(["OrdersSmall", "OrdersWide", "OrdersLookup", "PK"], tab.Indexes.Select(i => i.Name));
    }

    [Fact]
    public async Task InnerJoinSwitchesTargetAndKeepsCompositeKeysTogether()
    {
        var tab = await Load("SELECT a.Notes,b.Notes FROM Orders a JOIN Buyers b ON a.Code=b.Code AND b.Id=a.Id WHERE b.Id=7", true);
        Assert.Equal(2, tab.Rows.Count);
        Assert.Equal("Code, Id", tab.Selected!.Columns);
        Assert.Equal("BuyersSmall", tab.Indexes[0].Name);
        Assert.Equal("Conditional", tab.Indexes.Single(i => i.Name == "PK").Seek);
        tab.Selected = tab.Rows[1];
        Assert.Equal("OrdersSmall", tab.Indexes[0].Name);
        Assert.DoesNotContain(tab.Indexes, i => i.Name == "Other");
    }
}
