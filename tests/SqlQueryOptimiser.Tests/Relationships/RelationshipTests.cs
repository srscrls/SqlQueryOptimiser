using System.Transactions;
using SqlQueryOptimiser.Core;
using SqlQueryOptimiser.Core.Analysis;
using SqlQueryOptimiser.Infrastructure;
using SqlQueryOptimiser.ViewModels;

namespace SqlQueryOptimiser.Tests;

[Collection("Compression fixtures")]
public class RelationshipTests : IObjectCatalog
{
    private readonly ObjectMetadata parent = new(new("Parent", "dbo"), ObjectKind.Table,
        [new("Id", "int", false), new("Title", "int", false)],
        [new("PK", "CLUSTERED", true, [new("Id")], [], null, false, LeafPages: 42, Depth: 3)], null, 500);
    private ObjectMetadata child = new(new("Child", "dbo"), ObjectKind.Table,
        [new("Pid", "int", false), new("Flag", "bit", false)], [], null, 500);
    private const string Inner = "FROM dbo.Child c JOIN dbo.Parent p ON c.Pid=p.Id";
    private const string Left = "FROM dbo.Parent p LEFT JOIN dbo.Child c ON c.Pid=p.Id AND c.Flag=0";
    private string definition = "";

    public Task<ObjectMetadata?> FindAsync(ObjectName name, CancellationToken cancellationToken = default) =>
        Task.FromResult<ObjectMetadata?>(name.Name switch
        {
            "Parent" => parent,
            "Child" => child,
            _ => new(name, ObjectKind.View, [], [], definition, null)
        });

    private async Task<RelationshipReport> Analyse(string from, string projection = "p.Id")
    {
        definition = $"CREATE VIEW V AS SELECT {projection} AS Id,c.Flag {from}";
        var parsed = new ScriptDomQueryParser().Parse("SELECT v.Id FROM V v");
        var expanded = await new ScriptDomQueryExpander(this).ExpandAsync(parsed.Query!);
        return await RelationshipAnalysis.InspectAsync(expanded, null, default);
    }

    [Theory]
    [InlineData(false, "Untrusted")]
    [InlineData(true, "Disabled")]
    public async Task SimulatesTrustWithoutChangingTheCatalog(bool disabled, string status)
    {
        child = child with { ForeignKeys = [new("FK]Test", parent.Name, [new("Pid", "Id")], false, disabled)] };
        var report = await Analyse(Inner);
        var fk = Assert.Single(report.Findings);
        Assert.Equal(status, fk.Status);
        Assert.Equal("Not checked", fk.CheckResult);
        Assert.Contains("WITH CHECK CHECK CONSTRAINT [FK]]Test]", fk.ProposalSql);
        Assert.False(child.ForeignKeys[0].Trusted);
        var impact = Assert.Single(report.Impact);
        Assert.Equal("p", impact.Alias);
        Assert.Equal(42, report.ScanPages);
        Assert.Equal(3, impact.LookupPages);
    }

    [Fact]
    public async Task InfersDirectionAndKeepsRequiredParent()
    {
        var report = await Analyse("FROM dbo.Parent p JOIN dbo.Child c ON p.Id=c.Pid", "p.Title");
        var f = Assert.Single(report.Findings);
        Assert.Equal("Missing", f.Status);
        Assert.Contains("FOREIGN KEY ([Pid]) REFERENCES [dbo].[Parent] ([Id])", f.ProposalSql);
        Assert.Empty(report.Impact);
    }

    [Fact]
    public async Task NullableForeignKeyCannotProveExistence()
    {
        child = child with { Columns = [new("Pid", "int", true), new("Flag", "bit", false)] };
        var report = await Analyse(Inner);
        Assert.Contains("c.[Pid] IS NOT NULL", Assert.Single(report.Findings).CheckSql);
        Assert.Empty(report.Impact);
    }

    [Fact]
    public async Task UsesOnlyRightSideFilterAndResetsSelection()
    {
        var report = await Analyse(Left + " AND p.Title=1");
        var f = Assert.Single(report.Findings);
        Assert.Contains("WHERE [Flag] = 0", f.ProposalSql);
        Assert.DoesNotContain("Title", f.CheckSql);
        Assert.Equal("c", Assert.Single(report.Impact).Alias);
        var vm = new RelationshipsViewModel();
        vm.Load(report);
        Assert.Same(f, vm.Selected);
        vm.Load(new([f with { Violations = 2 }], [], true));
        Assert.Equal("Violations", vm.Selected!.CheckResult);
        Assert.Contains("1 failed", vm.Summary);
        vm.Load(RelationshipReport.Empty);
        Assert.Null(vm.Selected);
    }

    [Fact]
    public async Task SkipsSecurityFilteredTablesAndUnsupportedPredicates()
    {
        Assert.Empty((await Analyse(Inner + " OR p.Title=c.Pid")).Findings);
        child = child with { HasSecurityPolicy = true };
        Assert.Empty((await Analyse(Inner)).Findings);
    }

    [Fact]
    public async Task CompositeKeysFollowParentIndexOrderAndExcludeNullComponents()
    {
        var principal = parent with
        {
            Indexes = [new("UX", "NONCLUSTERED", true, [new("Title"), new("Id")], [], null, false)]
        };
        var dependent = child with { Columns = [new("Pid", "int", false), new("Other", "int", true)] };
        var parsed = new ScriptDomQueryParser().Parse("SELECT c.Pid " + Inner + " AND p.Title=c.Other").Query!;
        var query = new ExpandedQuery(parsed, parsed.Sql, parsed.References,
            parsed.References.ToDictionary(r => r.Id, r => r.Alias == "c" ? dependent : principal), []);
        var f = Assert.Single((await RelationshipAnalysis.InspectAsync(query, null, default)).Findings);
        Assert.Contains("FOREIGN KEY ([Other], [Pid])", f.ProposalSql);
        Assert.Contains("c.[Other] IS NOT NULL AND c.[Pid] IS NOT NULL", f.CheckSql);
    }

    [LocalDbFact]
    public async Task FailedUniquenessKeepsLeftJoinButAllowsIndependentForeignKeySimulation()
    {
        var suffix = Guid.NewGuid().ToString("N");
        var server = new ServerConnection(@"(localdb)\MSSQLLocalDB") { SampleIndexSizes = false };
        var factory = SqlDatabaseBrowser.Factory(server, "tempdb");
        using var transaction = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled);
        await using (var connection = await factory.OpenAsync())
        {
            await using var command = connection.CreateCommand();
            command.CommandText = $"""
                CREATE TABLE dbo.P{suffix}(Id int PRIMARY KEY);
                CREATE TABLE dbo.C{suffix}(Pid int NOT NULL);
                CREATE TABLE dbo.E{suffix}(Pid int, Flag bit);
                INSERT dbo.P{suffix} VALUES(1);
                INSERT dbo.C{suffix} VALUES(1);
                INSERT dbo.E{suffix} VALUES(1,0),(1,0);
                """;
            await command.ExecuteNonQueryAsync();
            command.CommandText = $"""
                CREATE VIEW dbo.V{suffix} AS SELECT c.Pid,e.Flag FROM dbo.C{suffix} c
                JOIN dbo.P{suffix} p ON p.Id=c.Pid
                LEFT JOIN dbo.E{suffix} e ON e.Pid=p.Id AND e.Flag=0
                """;
            await command.ExecuteNonQueryAsync();
        }
        var browser = new SqlDatabaseBrowser();
        var sql = $"SELECT v.Pid FROM dbo.V{suffix} v";
        var expanded = await new ScriptDomQueryExpander(browser.GetCatalog(server, "tempdb"))
            .ExpandAsync(new ScriptDomQueryParser().Parse(sql).Query!);
        var preview = await RelationshipAnalysis.InspectAsync(expanded, null, default);
        Assert.Equal(2, preview.Impact.Count);
        var report = await browser.ValidateAsync(server, "tempdb", expanded, default);
        Assert.Equal("p", Assert.Single(report.Impact).Alias);
        Assert.Equal("Clear", report.Findings.Single(f => f.Kind == RelationshipKind.ForeignKey).CheckResult);
        Assert.Empty(report.Findings.Single(f => f.Kind == RelationshipKind.UniqueIndex).ProposalSql);
    }

    [LocalDbFact]
    public async Task CountsOrphansAndFilteredGroupsWithoutApplyingChanges()
    {
        var suffix = Guid.NewGuid().ToString("N");
        var server = new ServerConnection(@"(localdb)\MSSQLLocalDB") { SampleIndexSizes = false };
        var factory = SqlDatabaseBrowser.Factory(server, "tempdb");
        using var transaction = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled);
        await using (var connection = await factory.OpenAsync())
        {
            await using var command = connection.CreateCommand();
            command.CommandText = $"""
                CREATE TABLE dbo.P{suffix}(Id int PRIMARY KEY);
                CREATE TABLE dbo.C{suffix}(Pid int NULL, Flag bit);
                INSERT dbo.P{suffix} VALUES(1);
                INSERT dbo.C{suffix} VALUES(1,0),(1,0),(1,0),(1,1),(2,1),(NULL,1);
                """;
            await command.ExecuteNonQueryAsync();
        }
        var browser = new SqlDatabaseBrowser();
        var sql = $"SELECT p.Id FROM dbo.C{suffix} c JOIN dbo.P{suffix} p ON p.Id=c.Pid " +
            $"LEFT JOIN dbo.C{suffix} e ON e.Pid=p.Id AND e.Flag=0";
        var expanded = await new ScriptDomQueryExpander(browser.GetCatalog(server, "tempdb"))
            .ExpandAsync(new ScriptDomQueryParser().Parse(sql).Query!);
        var report = await browser.ValidateAsync(server, "tempdb", expanded, default);
        Assert.True(report.Checked);
        Assert.Equal(2, report.Findings.Count);
        Assert.All(report.Findings, f => { Assert.Equal(1, f.Violations); Assert.Empty(f.ProposalSql); });
        Assert.Equal(2, report.Findings.Single(f => f.Kind == RelationshipKind.UniqueIndex).AffectedRows);
        Assert.Empty((await browser.GetCatalog(server, "tempdb").FindAsync(new($"C{suffix}", "dbo")))!.ForeignKeys);
    }
}
