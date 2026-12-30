using SqlQueryOptimiser.Core.Analysis;
using SqlQueryOptimiser.Infrastructure;

namespace SqlQueryOptimiser.Tests;

public class ScriptDomDependencyAnalyserTests : IObjectCatalog
{
    private readonly Dictionary<string, ObjectMetadata> objects = new(StringComparer.OrdinalIgnoreCase);

    public ScriptDomDependencyAnalyserTests()
    {
        Add("People", ["Id", "Name", "ManagerId", "City"], indexes:
        [
            new("PK", "CLUSTERED", true, [new("Id")], [], null, false),
            new("ByCity", "NONCLUSTERED", false, [new("City")], ["Name"], null, false),
            new("MissingName", "NONCLUSTERED", false, [new("City")], [], null, false),
            new("Disabled", "NONCLUSTERED", false, [new("City")], ["Name"], null, true),
            new("Filtered", "NONCLUSTERED", false, [new("City")], ["Name"], "City IS NOT NULL", false)
        ]);
        Add("Orders", ["Id", "PersonId", "Amount"]);
    }

    private void Add(string name, string[] columns, ObjectKind kind = ObjectKind.Table,
        string? definition = null, IndexMetadata[]? indexes = null) =>
        objects[name] = new(new(name, "dbo"), kind,
            columns.Select(c => new ColumnMetadata(c, "int", false)).ToArray(), indexes ?? [], definition, null);

    public Task<ObjectMetadata?> FindAsync(ObjectName name, CancellationToken cancellationToken = default) =>
        Task.FromResult(objects.GetValueOrDefault(name.Name));

    private async Task<DependencyAnalysis> Analyse(string sql, bool expectWarnings = false)
    {
        var parsed = new ScriptDomQueryParser().Parse(sql);
        Assert.Empty(parsed.Diagnostics);
        var expanded = await new ScriptDomQueryExpander(this).ExpandAsync(parsed.Query!);
        Assert.Empty(expanded.Diagnostics);
        var analysis = new ScriptDomDependencyAnalyser().Analyse(expanded);
        if (!expectWarnings) Assert.Empty(analysis.Diagnostics);
        return analysis;
    }

    private static void Check(ObjectDependency table, string name, params ColumnUse[] expected)
    {
        var column = Assert.Single(table.Columns, c => c.Name == name);
        Assert.Equal(expected.Order(), column.Uses.Order());
    }

    [Fact]
    public async Task DistinguishesRolesAndIncludesImplicitClusteredKey()
    {
        var result = await Analyse("""
            SELECT p.Id, p.Name, o.Amount FROM dbo.People p
            JOIN dbo.Orders o ON o.PersonId = p.Id
            WHERE p.City = 'York' AND o.Amount > 0
            """);
        var people = result.Dependencies[0];
        Check(people, "Id", ColumnUse.Projection, ColumnUse.Join);
        Check(people, "Name", ColumnUse.Projection);
        Check(people, "City", ColumnUse.Filter);
        Assert.Equal(["PK", "ByCity"], people.CandidateIndexes);
        Check(result.Dependencies[1], "Amount", ColumnUse.Projection, ColumnUse.Filter);
        Check(result.Dependencies[1], "PersonId", ColumnUse.Join);
    }

    [Fact]
    public async Task SelfJoinKeepsAliasesSeparate()
    {
        var result = await Analyse("SELECT m.Name FROM People p JOIN People m ON p.ManagerId=m.Id");
        Assert.Equal("ManagerId", Assert.Single(result.Dependencies[0].Columns).Name);
        Check(result.Dependencies[1], "Name", ColumnUse.Projection);
        Check(result.Dependencies[1], "Id", ColumnUse.Join);
        Assert.Equal(["PK"], result.Dependencies[0].CandidateIndexes);
    }

    [Fact]
    public async Task NestedViewPrunesUnusedOutputsAndRetainsInternalPredicates()
    {
        Add("V", ["Person", "Town", "Unused"], ObjectKind.View,
            "CREATE VIEW dbo.V AS SELECT Name AS Person, City AS Town, ManagerId AS Unused FROM dbo.People WHERE Id>0");
        Add("W", ["Label", "Town"], ObjectKind.View,
            "CREATE VIEW dbo.W AS SELECT Person AS Label, Town FROM dbo.V");
        var result = await Analyse("SELECT Label FROM dbo.W WHERE Town='York'");
        var table = Assert.Single(result.Dependencies);
        Assert.Equal(3, table.Columns.Count);
        Check(table, "Name", ColumnUse.Projection);
        Check(table, "City", ColumnUse.Filter);
        Check(table, "Id", ColumnUse.Filter);
    }

    [Fact]
    public async Task InlineFunctionAndScalarFunctionTraceUnderlyingTables()
    {
        Add("FindPeople", ["Name"], ObjectKind.InlineTableValuedFunction,
            "CREATE FUNCTION dbo.FindPeople(@id int) RETURNS TABLE AS RETURN SELECT Name FROM dbo.People WHERE Id=@id");
        Add("Cost", [], ObjectKind.ScalarFunction,
            "CREATE FUNCTION dbo.Cost() RETURNS int AS BEGIN RETURN (SELECT MAX(Amount) FROM dbo.Orders); END");
        var result = await Analyse("SELECT p.Name, dbo.Cost() FROM dbo.FindPeople(1) p");
        Check(result.Dependencies.Single(d => d.Columns.Count == 1), "Amount", ColumnUse.Projection, ColumnUse.FunctionArgument);
        var people = result.Dependencies.Single(d => d.Columns.Count == 2);
        Check(people, "Id", ColumnUse.Filter);
        Check(people, "Name", ColumnUse.Projection);
    }

    [Fact]
    public async Task MultiStatementFunctionReadsInsertSelect()
    {
        Add("Active", ["Person"], ObjectKind.MultiStatementTableValuedFunction, """
            CREATE FUNCTION dbo.Active() RETURNS @r TABLE(Person int)
            AS BEGIN INSERT @r SELECT PersonId FROM dbo.Orders WHERE Amount > 0; RETURN; END
            """);
        var result = await Analyse("SELECT Person FROM dbo.Active()");
        var table = Assert.Single(result.Dependencies);
        Check(table, "PersonId", ColumnUse.Projection);
        Check(table, "Amount", ColumnUse.Filter);
    }

    [Fact]
    public async Task CteAndDerivedTablePropagateRenamedColumns()
    {
        var result = await Analyse("""
            WITH c(n, k) AS (SELECT Name, Id FROM People)
            SELECT d.label FROM (SELECT n AS label, k FROM c) d WHERE d.k=1
            """);
        var table = Assert.Single(result.Dependencies);
        Check(table, "Name", ColumnUse.Projection);
        Check(table, "Id", ColumnUse.Filter);
    }

    [Fact]
    public async Task CorrelatedSubqueryResolvesOuterAlias()
    {
        var result = await Analyse("SELECT Name FROM People p WHERE EXISTS (SELECT 1 FROM Orders o WHERE o.PersonId=p.Id)");
        Check(result.Dependencies[0], "Id", ColumnUse.Filter);
        Check(result.Dependencies[1], "PersonId", ColumnUse.Filter);
    }

    [Fact]
    public async Task QualifiedStarAndCountStarHaveDifferentRequirements()
    {
        var result = await Analyse("SELECT p.* FROM People p CROSS JOIN Orders o; SELECT COUNT(*) FROM Orders");
        Assert.Equal(4, result.Dependencies[0].Columns.Count);
        Assert.Empty(result.Dependencies[1].Columns);
        Assert.Empty(result.Dependencies[2].Columns);
        Assert.Empty(result.Dependencies[2].CandidateIndexes);
    }

    [Fact]
    public async Task ResolvesGroupingHavingAndOrderAliases()
    {
        var result = await Analyse("SELECT City AS Town, COUNT(*) FROM People GROUP BY City HAVING COUNT(Id)>1 ORDER BY Town");
        var table = Assert.Single(result.Dependencies);
        Check(table, "City", ColumnUse.Projection, ColumnUse.Grouping, ColumnUse.Ordering);
        Check(table, "Id", ColumnUse.Filter, ColumnUse.FunctionArgument);
    }

    [Theory]
    [InlineData("SELECT Id FROM People p JOIN Orders o ON p.Id=o.PersonId", "Ambiguous")]
    [InlineData("SELECT Name, Missing FROM People", "Unresolved")]
    public async Task UncertainBindingSuppressesIndexSuggestions(string sql, string message)
    {
        var result = await Analyse(sql, true);
        Assert.Contains(result.Diagnostics, d => d.Message.Contains(message));
        Assert.All(result.Dependencies, d => Assert.Empty(d.CandidateIndexes));
    }

    [Fact]
    public async Task ExistsStarOnlyNeedsPredicateColumns()
    {
        var result = await Analyse("SELECT 1 WHERE EXISTS (SELECT * FROM People WHERE City='York')");
        var table = Assert.Single(result.Dependencies);
        Assert.Single(table.Columns);
        Check(table, "City", ColumnUse.Filter);
    }

    [Fact]
    public async Task WindowColumnsHaveIndependentRoles()
    {
        var result = await Analyse("SELECT ROW_NUMBER() OVER (PARTITION BY City ORDER BY Id) FROM People");
        var table = Assert.Single(result.Dependencies);
        Check(table, "City", ColumnUse.Grouping);
        Check(table, "Id", ColumnUse.Ordering);
    }
}
