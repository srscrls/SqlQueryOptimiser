using SqlQueryOptimiser.Core.Analysis;
using SqlQueryOptimiser.Infrastructure;

namespace SqlQueryOptimiser.Tests;

public class ScriptDomQueryParserTests
{
    private readonly IQueryParser parser = new ScriptDomQueryParser();

    private ParsedQuery Parse(string sql)
    {
        var result = parser.Parse(sql);
        Assert.Empty(result.Diagnostics);
        Assert.NotNull(result.Query);
        Assert.Equal(sql, result.Query.Sql);
        return result.Query;
    }

    [Fact]
    public void PreservesMultipartNamesAndSelfJoinOccurrences()
    {
        var query = Parse("""
            SELECT * FROM [Server A].[Sales].[hr].[Staff] AS e
            JOIN [Server A].[Sales].[hr].[Staff] m ON e.ManagerId = m.Id
            """);
        var staff = new ObjectName("Staff", "hr", "Sales", "Server A");
        Assert.Equal(new ObjectReference(new(1), staff, "e"), query.References[0]);
        Assert.Equal(new ObjectReference(new(2), staff, "m"), query.References[1]);
    }

    [Fact]
    public void CteNamesAreLocalToOneStatementAndDoNotHideQualifiedObjects()
    {
        var query = Parse("""
            WITH tree AS (
                SELECT Id FROM dbo.tree
                UNION ALL SELECT t.Id FROM tree t
            ), leaves AS (SELECT * FROM TREE)
            SELECT * FROM leaves;
            SELECT * FROM tree;
            """);
        Assert.Equal([new ObjectName("tree", "dbo"), new ObjectName("tree")],
            query.References.Select(r => r.Name));
    }

    [Fact]
    public void VisitsSubqueriesAndFunctionsInSourceOrder()
    {
        var query = Parse("""
            SELECT COALESCE(Sales.dbo.Price(p.Id), 0)
            FROM (SELECT Id FROM dbo.Products) p
            CROSS APPLY dbo.Discounts(p.Id) d
            WHERE EXISTS (SELECT 1 FROM dbo.Stock s WHERE s.Id = p.Id)
            """);
        Assert.Equal(["Price", "Products", "Discounts", "Stock"], query.References.Select(r => r.Name.Name));
        Assert.Equal(new ObjectName("Price", "dbo", "Sales"), query.References[0].Name);
        Assert.Equal("d", query.References[2].Alias);
    }

    [Fact]
    public void IgnoresCommentsLiteralsAndBuiltIns() =>
        Assert.Empty(Parse("SELECT LEN('FROM Fake') -- JOIN Fake").References);

    [Fact]
    public void PreservesQuotedIdentifiersAcrossBatches()
    {
        var query = Parse("SELECT * FROM \"Order Details\"\nGO\nSELECT * FROM [a]]b]");
        Assert.Equal(["Order Details", "a]b"], query.References.Select(r => r.Name.Name));
        Assert.Equal(new ReferenceId(2), query.References[1].Id);
    }

    [Theory]
    [InlineData("")]
    [InlineData("-- empty")]
    [InlineData("SELECT * INTO dbo.CopyTable FROM dbo.T")]
    [InlineData("SELECT 1; DELETE FROM dbo.T")]
    [InlineData("EXEC dbo.RunReport")]
    public void RejectsUnsupportedInputWithoutPartialResults(string sql)
    {
        var result = parser.Parse(sql);
        Assert.Null(result.Query);
        Assert.Contains(result.Diagnostics, d => d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public void SyntaxErrorsIncludePosition()
    {
        var result = parser.Parse("SELECT 1;\nSELECT FROM dbo.T");
        Assert.Null(result.Query);
        Assert.Contains(result.Diagnostics, d => d.Message.Contains("line 2, column"));
    }
}
