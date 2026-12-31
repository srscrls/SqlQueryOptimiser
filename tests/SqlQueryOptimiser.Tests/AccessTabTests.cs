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
        var parsed = new ScriptDomQueryParser().Parse(sql);
        Assert.Empty(parsed.Diagnostics);
        var expanded = await new ScriptDomQueryExpander(this).ExpandAsync(parsed.Query!);
        Assert.Empty(expanded.Diagnostics);
        var analysis = new ScriptDomDependencyAnalyser().Analyse(expanded);
        Assert.Empty(analysis.Diagnostics);
        var tab = new AccessTabViewModel();
        tab.Load(new DependencyReport(analysis, []), joins);
        return tab;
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
        tab.ShowScanLookups = true;
        Assert.Equal("Scan + Key lookup", tab.Indexes.Last().State);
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
        Assert.Contains(tab.Rows, r => r.Sql.Contains("OR") && r.Seek == "Unknown");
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
