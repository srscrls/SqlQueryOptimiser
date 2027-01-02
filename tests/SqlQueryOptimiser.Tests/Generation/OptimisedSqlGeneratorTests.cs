using System.Text.RegularExpressions;
using SqlQueryOptimiser.Core.Analysis;
using SqlQueryOptimiser.Infrastructure;

namespace SqlQueryOptimiser.Tests;

public class OptimisedSqlGeneratorTests
{
    private static (ExpandedQuery Query, JoinPlan Plan) Fixture(string sql, params int[] order)
    {
        var parsed = new ScriptDomQueryParser().Parse(sql);
        Assert.Empty(parsed.Diagnostics);
        var original = parsed.Query!;
        var tables = original.References.ToDictionary(r => r.Id, r => new ObjectMetadata(r.Name, ObjectKind.Table,
            [], [new($"IX ] {r.Id.Value}", "NONCLUSTERED", false, [new("Id")], [], null, false)], null, 10));
        var query = new ExpandedQuery(original, sql, original.References, tables, []);
        var steps = order.Select((id, i) => new JoinStep(i + 1, new(id), "unused label",
            i == 0 ? "Start" : i == 1 ? "Nested loops" : "Hash join", $"IX ] {id}",
            i == 1 ? "Seek + lookup" : "Scan", 1, 2)).ToArray();
        return (query, new JoinPlan("Test", steps));
    }

    private static string Generate(string sql, params int[] order)
    {
        var (query, plan) = Fixture(sql, order);
        var result = new OptimisedSqlGenerator().Generate(query, plan);
        Assert.True(result.Sql.Length > 0, result.Message);
        Assert.Empty(new ScriptDomQueryParser().Parse(result.Sql).Diagnostics);
        return Regex.Replace(result.Sql, @"\s+", " ");
    }

    [Fact]
    public void KeepsEachJoinWithItsTableHintsAndConditionOnOneLine()
    {
        var (query, plan) = Fixture("""
            SELECT a.Id FROM A a
            JOIN B b ON a.Id=b.Id AND a.Kind=b.Kind AND b.Label='two  spaces'
            JOIN C c ON b.Id=c.Id
            WHERE a.Id=1
            """, 1, 2, 3);
        var result = new OptimisedSqlGenerator().Generate(query, plan);
        var lines = result.Sql.Split('\n').Select(line => line.Trim()).ToArray();
        Assert.Contains("INNER LOOP JOIN B AS b WITH (INDEX ([IX ]] 2]), FORCESEEK) ON a.Id = b.Id AND a.Kind = b.Kind AND b.Label = 'two  spaces'", lines);
        Assert.Contains("INNER HASH JOIN C AS c WITH (INDEX ([IX ]] 3]), FORCESCAN) ON b.Id = c.Id", lines);
    }

    [Fact]
    public void ReordersThreeTablesAndPreservesEveryConjunct()
    {
        var output = Generate("""
            SELECT DISTINCT a.Id, b.Id, c.Id FROM A a
            JOIN B b ON a.Id=b.Id AND (a.Flag=1 OR b.Flag=2)
            JOIN C c ON b.Id=c.Id AND c.Kind=b.Kind
            WHERE a.Id>5 ORDER BY c.Id
            """, 3, 2, 1);
        Assert.Contains("SELECT DISTINCT a.Id, b.Id, c.Id FROM C AS c", output);
        Assert.Contains("INNER LOOP JOIN B AS b WITH (INDEX ([IX ]] 2]), FORCESEEK)", output);
        Assert.Contains("INNER HASH JOIN A AS a WITH (INDEX ([IX ]] 1]), FORCESCAN)", output);
        Assert.True(output.IndexOf("b.Id = c.Id", StringComparison.Ordinal) < output.IndexOf("INNER HASH", StringComparison.Ordinal));
        Assert.Contains("c.Kind = b.Kind", output);
        Assert.Contains("a.Flag = 1 OR b.Flag = 2", output);
        Assert.Contains("a.Id = b.Id", output);
        Assert.Contains("WHERE a.Id > 5 ORDER BY c.Id OPTION (FORCE ORDER)", output);
    }

    [Fact]
    public void ReplacesHintsAndPreservesOtherOptions()
    {
        var output = Generate("""
            SELECT a.Id FROM A a WITH (NOLOCK, INDEX (oldName), FORCESEEK)
            INNER HASH JOIN B b WITH (FORCESCAN) ON b.Id=a.Id
            OPTION (MAXDOP 1, FORCE ORDER, HASH JOIN)
            """, 1, 2);
        Assert.DoesNotContain("oldName", output);
        Assert.DoesNotContain("HASH JOIN", output);
        Assert.Contains("NOLOCK", output);
        Assert.Contains("MAXDOP 1", output);
        Assert.Single(Regex.Matches(output, "FORCE ORDER"));
        Assert.Single(Regex.Matches(output, "FORCESEEK"));
        Assert.Single(Regex.Matches(output, "FORCESCAN"));
    }

    [Fact]
    public void PreservesWildcardOrderAndSelfJoinAliases()
    {
        var output = Generate("SELECT * FROM A a JOIN A b ON a.Id=b.ParentId", 2, 1);
        Assert.Contains("SELECT a.*, b.* FROM A AS b WITH (INDEX ([IX ]] 2])", output);
        Assert.Contains("JOIN A AS a WITH (INDEX ([IX ]] 1])", output);
    }

    [Fact]
    public void ReversesRightJoinWithoutMovingOnFilterToWhere()
    {
        var output = Generate("SELECT a.Id FROM A a RIGHT JOIN B b ON a.Id=b.Id AND a.Flag=1", 2, 1);
        Assert.Contains("FROM B AS b", output);
        Assert.Contains("LEFT OUTER LOOP JOIN A AS a", output);
        Assert.Contains("ON a.Id = b.Id AND a.Flag = 1", output);
    }

    [Theory]
    [InlineData("SELECT a.Id FROM A a LEFT JOIN B b ON a.Id=b.Id")]
    [InlineData("SELECT a.Id FROM A a JOIN B b ON Id=b.ParentId")]
    [InlineData("SELECT * FROM A; SELECT * FROM B")]
    public void DeclinesUnsafeRewrites(string sql)
    {
        var (query, plan) = Fixture(sql, 2, 1);
        var result = new OptimisedSqlGenerator().Generate(query, plan);
        Assert.Empty(result.Sql);
        Assert.NotEmpty(result.Message);
    }

    [Fact]
    public void MissingPlanExplainsWhyPreviewIsEmpty()
    {
        var (query, _) = Fixture("SELECT 1");
        Assert.Equal(new SqlPreview("", "No plan"), new OptimisedSqlGenerator().Generate(query, new("No plan", [])));
    }
}
