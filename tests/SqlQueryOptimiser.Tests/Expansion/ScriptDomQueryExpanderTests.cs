using SqlQueryOptimiser.Core.Analysis;
using SqlQueryOptimiser.Infrastructure;

namespace SqlQueryOptimiser.Tests;

public class ScriptDomQueryExpanderTests
{
    private readonly ScriptDomQueryParser parser = new();
    private readonly Catalog catalog = new();

    private Task<ExpandedQuery> Expand(string sql, CancellationToken token = default)
    {
        var parsed = parser.Parse(sql);
        Assert.Empty(parsed.Diagnostics);
        return new ScriptDomQueryExpander(catalog).ExpandAsync(parsed.Query!, token);
    }

    [Theory]
    [InlineData("SELECT DISTINCT v.Id FROM V v", false, false)]
    [InlineData("SELECT DISTINCT Id FROM V", false, false)]
    [InlineData("SELECT v.Id FROM V v", true, false)]
    [InlineData("SELECT DISTINCT v.Id FROM V v WHERE v.Flag = 1", true, false)]
    [InlineData("SELECT DISTINCT v.* FROM V v", true, true)]
    [InlineData("SELECT DISTINCT v.Id, COUNT(*) FROM V v GROUP BY v.Id", true, true)]
    public async Task PreviewPreservesRequiredColumnsAndMultiplicity(string sql, bool leftJoin, bool extra)
    {
        catalog.Add("V", ObjectKind.View, """
            CREATE VIEW V AS SELECT a.Id, a.Extra, b.Enabled AS Flag
            FROM A a INNER JOIN C c ON c.Id=a.Id
            LEFT JOIN B b ON b.Id=a.Id
            """);
        foreach (var name in new[] { "A", "B", "C" }) catalog.Add(name, ObjectKind.Table);
        var result = await Expand(sql);
        Assert.Empty(parser.Parse(result.ExpandedSql).Diagnostics);
        Assert.Equal(leftJoin, result.ExpandedSql.Contains("LEFT JOIN"));
        Assert.Equal(extra, result.ExpandedSql.Contains("a.Extra"));
        Assert.Contains("INNER JOIN C", result.ExpandedSql);
        Assert.Equal(leftJoin ? 3 : 2, result.UnderlyingTables.Count());
    }

    [Fact]
    public async Task PreviewKeepsJoinUsedByViewFilter()
    {
        catalog.Add("V", ObjectKind.View, """
            CREATE VIEW V AS SELECT a.Id, a.Extra FROM A a
            LEFT JOIN B b ON b.Id=a.Id LEFT JOIN C c ON c.Id=b.Id WHERE b.Enabled=1
            """);
        foreach (var name in new[] { "A", "B", "C" }) catalog.Add(name, ObjectKind.Table);
        var result = await Expand("SELECT DISTINCT v.Id FROM V v");
        Assert.Empty(parser.Parse(result.ExpandedSql).Diagnostics);
        Assert.Contains("LEFT JOIN B", result.ExpandedSql);
        Assert.DoesNotContain("LEFT JOIN C", result.ExpandedSql);
        Assert.Contains("WHERE b.Enabled=1", result.ExpandedSql);
    }

    [Fact]
    public async Task SharedViewMaintainsBothPathsAndCachesMetadata()
    {
        catalog.Add("A", ObjectKind.View, "CREATE VIEW dbo.A AS SELECT Id FROM dbo.B");
        catalog.Add("B", ObjectKind.View, "ALTER VIEW dbo.B AS SELECT Id FROM dbo.BaseTable");
        catalog.Add("BaseTable", ObjectKind.Table);
        var result = await Expand("SELECT * FROM dbo.A a JOIN dbo.A b ON a.Id=b.Id");
        Assert.Empty(result.Diagnostics);
        Assert.Equal(3, catalog.Lookups);
        Assert.Equal(6, result.ResolvedObjects.Count);
        Assert.Equal(["BaseTable", "BaseTable"], result.UnderlyingTables.Select(t => t.Name.Name));
        Assert.Equal(6, result.References.Select(r => r.Id).Distinct().Count());
        Assert.Equal([1, 3, 2, 5], result.References.Skip(2).Select(r => r.ExpandedFrom!.Value.Value));
        Assert.Contains("dbo.BaseTable", result.ExpandedSql);
        Assert.Contains("AS [a]", result.ExpandedSql);
        Assert.Contains("AS [b]", result.ExpandedSql);
        Assert.Empty(parser.Parse(result.ExpandedSql).Diagnostics);
    }

    [Fact]
    public async Task TraversesProceduralBodiesAndIgnoresReturnTableVariables()
    {
        catalog.Add("Items", ObjectKind.MultiStatementTableValuedFunction, """
            CREATE OR ALTER FUNCTION dbo.Items(@id int) RETURNS @r TABLE (Id int)
            AS BEGIN
              INSERT INTO @r SELECT dbo.Price(Id) FROM dbo.Orders WHERE Id = @id;
              RETURN;
            END
            """);
        catalog.Add("Price", ObjectKind.ScalarFunction, """
            CREATE FUNCTION dbo.Price(@id int) RETURNS int AS BEGIN
              DECLARE @p int;
              SELECT @p = Amount FROM dbo.Prices WHERE Id = @id;
              IF @p IS NULL RETURN 0;
              RETURN @p;
            END
            """);
        catalog.Add("Prices", ObjectKind.Table);
        catalog.Add("Orders", ObjectKind.Table);
        var result = await Expand("SELECT * FROM dbo.Items(3) AS i");
        Assert.Empty(result.Diagnostics);
        Assert.Equal(["Items", "Price", "Prices", "Orders"], result.References.Select(r => r.Name.Name));
        Assert.Equal(result.References[1].Id, result.References[2].ExpandedFrom);
        Assert.StartsWith(result.Original.Sql, result.ExpandedSql);
        Assert.Contains("dbo.Prices", result.ExpandedSql);
        Assert.Contains("INSERT INTO @r", result.ExpandedSql);
        Assert.Empty(parser.Parse(result.ExpandedSql).Diagnostics);
    }

    [Fact]
    public async Task InlineFunctionsBindNestedArgumentsWithoutChangingLiterals()
    {
        catalog.Add("OuterFn", ObjectKind.InlineTableValuedFunction,
            "CREATE FUNCTION dbo.OuterFn(@x int) RETURNS TABLE AS RETURN (SELECT * FROM dbo.InnerFn(@x) i)");
        catalog.Add("InnerFn", ObjectKind.InlineTableValuedFunction,
            "CREATE FUNCTION dbo.InnerFn(@y int) RETURNS TABLE AS RETURN SELECT '@y' AS Label FROM dbo.T WHERE Id=@y");
        catalog.Add("T", ObjectKind.Table);
        var result = await Expand("SELECT * FROM dbo.OuterFn(42) f");
        Assert.Empty(result.Diagnostics);
        Assert.Contains("dbo.T", result.ExpandedSql);
        Assert.Contains("'@y'", result.ExpandedSql);
        Assert.DoesNotContain("@x", result.ExpandedSql);
        Assert.Contains("42", result.ExpandedSql);
        Assert.Empty(parser.Parse(result.ExpandedSql).Diagnostics);
    }

    [Fact]
    public async Task CycleStopsOnlyItsOwnBranch()
    {
        catalog.Add("A", ObjectKind.View, "CREATE VIEW dbo.A AS SELECT dbo.F() AS X FROM dbo.T");
        catalog.Add("F", ObjectKind.ScalarFunction,
            "CREATE FUNCTION dbo.F() RETURNS int AS BEGIN RETURN (SELECT X FROM dbo.A); END");
        catalog.Add("T", ObjectKind.Table);
        var result = await Expand("SELECT * FROM A");
        var diagnostic = Assert.Single(result.Diagnostics);
        Assert.Contains("dbo.A -> dbo.F -> dbo.A", diagnostic.Message);
        Assert.Equal(result.References[2].Id, diagnostic.Reference);
        Assert.Equal(ObjectKind.Table, result.ResolvedObjects[result.References.Last().Id].Kind);
    }

    [Fact]
    public async Task PreservesCteScopeAndReportsMissingObjects()
    {
        catalog.Add("A", ObjectKind.View, "CREATE VIEW dbo.A AS WITH c AS (SELECT * FROM dbo.Missing) SELECT * FROM c");
        var result = await Expand("SELECT * FROM dbo.A");
        Assert.Equal(2, result.References.Count);
        Assert.Equal(result.References.Last().Id, Assert.Single(result.Diagnostics).Reference);
        Assert.Single(result.ResolvedObjects);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("CREATE VIEW dbo.A AS SELECT FROM")]
    [InlineData("DELETE FROM dbo.T")]
    public async Task UnavailableOrInvalidDefinitionRetainsOriginalReference(string? definition)
    {
        catalog.Add("A", ObjectKind.View, definition);
        var result = await Expand("SELECT * FROM dbo.A");
        Assert.Equal(result.Original.Sql, result.ExpandedSql);
        Assert.Equal(Assert.Single(result.References).Id, Assert.Single(result.Diagnostics).Reference);
    }

    [Fact]
    public async Task CancellationStopsBeforeCatalogAccess()
    {
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Expand("SELECT * FROM dbo.A", new(true)));
        Assert.Equal(0, catalog.Lookups);
    }

    private sealed class Catalog : IObjectCatalog
    {
        private readonly Dictionary<string, ObjectMetadata> objects = [];
        public int Lookups { get; private set; }

        public void Add(string name, ObjectKind kind, string? definition = null) =>
            objects.Add(name, new(new(name, "dbo"), kind, [], [], definition, null));

        public Task<ObjectMetadata?> FindAsync(ObjectName name, CancellationToken cancellationToken = default)
        {
            Lookups++;
            return Task.FromResult(objects.GetValueOrDefault(name.Name));
        }
    }
}
