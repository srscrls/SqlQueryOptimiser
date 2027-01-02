using SqlQueryOptimiser.Core;
using SqlQueryOptimiser.Core.Analysis;
using SqlQueryOptimiser.Infrastructure;
using SqlQueryOptimiser.ViewModels;

namespace SqlQueryOptimiser.Tests;

public class RecommendationTests : IObjectCatalog
{
    private readonly RecommendationsViewModel vm = new(new IndexRecommender(new IndexSizeEstimator()),
        new IndexScenarioOptimiser(new IndexAnalyser()), new IndexScriptGenerator());
    private bool covered;

    public Task<ObjectMetadata?> FindAsync(ObjectName name, CancellationToken cancellationToken = default)
    {
        var small = name.Name == "Users";
        var rows = small ? 5 : 100000;
        var pk = new IndexMetadata("PK", "CLUSTERED", true, [new("Id")], [], null, false,
            rows, null, small ? 1 : 5000, small ? 1 : 3, 1);
        var ix = new IndexMetadata("IX", "NONCLUSTERED", false, [new("Code")], covered ? ["Amount"] : [],
            null, false, rows, null, 150, 2, 10);
        return Task.FromResult<ObjectMetadata?>(new(name, ObjectKind.Table,
            [new("Id", "int", false), new("Amount", "int", false), new("Code", "int", false)],
            small ? [pk] : [pk, ix], null, rows));
    }

    private async Task<DependencyAnalysis> Analyse(string sql)
    {
        var parsed = new ScriptDomQueryParser().Parse(sql);
        var expanded = await new ScriptDomQueryExpander(this).ExpandAsync(parsed.Query!);
        var analysis = new ScriptDomDependencyAnalyser().Analyse(expanded);
        Assert.Empty(analysis.Diagnostics);
        vm.Load(new(analysis, []));
        return analysis;
    }

    [Fact]
    public async Task CoveringCandidateRemovesLookupsAndCanBeDeselected()
    {
        var analysis = await Analyse("SELECT Id, Amount FROM Orders WHERE Code=7");
        var row = Assert.Single(vm.Rows, r => r.Candidate.Index.FilterPredicate == null);
        Assert.Equal("Amount", row.Includes);
        Assert.Equal("IX", row.Overlap);
        Assert.Equal(["Id"], row.Candidate.Size.ImplicitColumns);
        Assert.Equal(32d, vm.Baseline!.Pages);
        Assert.True(row.Used);
        Assert.Equal(30d, row.TableSaving);
        Assert.Equal(2d, vm.Simulation!.Pages);
        Assert.Contains("INCLUDE ([Amount])", vm.SelectedSql);
        Assert.Equal(2, analysis.Query.ResolvedObjects.Values.Single().Indexes.Count);
        row.Included = false;
        Assert.Same(vm.Baseline, vm.Simulation);
        Assert.Empty(vm.SelectedSql);
        Assert.False(row.Used);
        Assert.Equal(0d, row.TableSaving);
        row.Included = true;
        Assert.Equal(2d, vm.Simulation!.Pages);
        vm.Load(null);
        Assert.Empty(vm.Rows);
        Assert.Null(vm.Selected);
    }

    [Fact]
    public async Task ExistingCoverIsSuppressed()
    {
        covered = true;
        await Analyse("SELECT Amount FROM Orders WHERE Code=7");
        Assert.DoesNotContain(vm.Rows, r => r.Candidate.Index.FilterPredicate == null && r.Candidate.Purpose.Contains("covering"));
    }

    [Fact]
    public async Task ReplansJoinAndKeepsOriginalAccessSeparate()
    {
        await Analyse("SELECT a.Amount FROM Users u JOIN Orders a ON u.Id=a.Code");
        Assert.True(vm.Simulation!.Pages < vm.Baseline!.Pages);
        Assert.Equal(11d, vm.Simulation.Pages);
        Assert.Equal("Nested loops", vm.Simulation.Plan.Steps[1].Algorithm);
        Assert.StartsWith("IX_Suggested", vm.ProposedSteps[1].Index);
        Assert.Equal("IX", vm.CurrentSteps[1].Index);
    }

    [Fact]
    public async Task QuotesIdentifiersAndKeepsEqualityAheadOfRange()
    {
        await Analyse("SELECT Amount FROM [Odd]]Name] WHERE Id>3 AND Code=7");
        Assert.Contains("ON [Odd]]Name] ([Code], [Id])", vm.SelectedSql);

        var parser = new Microsoft.SqlServer.TransactSql.ScriptDom.TSql170Parser(true);
        using var reader = new StringReader(vm.SelectedSql);
        parser.Parse(reader, out var errors);
        Assert.Empty(errors);
    }

    [Fact]
    public async Task SharedIndexAppliesToBothAliasesOnce()
    {
        await Analyse("SELECT a.Amount, b.Amount FROM Orders a JOIN Orders b ON a.Code=b.Code");
        var candidate = Assert.Single(vm.Rows).Candidate;
        Assert.Equal(2, vm.Simulation!.Costs.Count);
        Assert.All(vm.Simulation.Costs.Values, c => Assert.Contains(c.Paths, p => p.Index == candidate.Index.Name));
    }
}
