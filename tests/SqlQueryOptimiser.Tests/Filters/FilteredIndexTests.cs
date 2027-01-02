using SqlQueryOptimiser.Core;
using SqlQueryOptimiser.Core.Analysis;
using SqlQueryOptimiser.Infrastructure;
using SqlQueryOptimiser.ViewModels;

namespace SqlQueryOptimiser.Tests;

[Collection("Compression fixtures")]
public class FilteredIndexTests : IObjectCatalog
{
    private string filter = "([Status]=(1))";
    private static readonly IndexMetadata Primary = new("PK", "CLUSTERED", true, [new("Id")], [], null, false,
        10000, null, 500, 3);
    private static readonly IndexMetadata ByStatus = new("AllStatus", "NONCLUSTERED", false, [new("Status")],
        [], null, false, 10000, null, 50, 2, 500)
        { Histogram = [new(1, 50, 0, 0, 0), new(2, 9950, 0, 0, 0)] };
    public Task<ObjectMetadata?> FindAsync(ObjectName name, CancellationToken cancellationToken = default) =>
        Task.FromResult<ObjectMetadata?>(new(name, ObjectKind.Table,
            [new("Id", "int", false), new("Status", "int", true), new("Code", "int", false), new("Text", "nvarchar(40)", false)],
            [Primary, ByStatus, new("Active", "NONCLUSTERED", false, [new("Code")], ["Text"], filter, false, 50, null, 2, 2, 5)],
            null, 10000));

    private async Task<DependencyAnalysis> Analyse(string sql, string parameters = "")
    {
        var parsed = new ScriptDomQueryParser().Parse(sql);
        Assert.Empty(parsed.Diagnostics);
        var expanded = await new ScriptDomQueryExpander(this).ExpandAsync(parsed.Query!);
        var result = new ScriptDomDependencyAnalyser().Analyse(expanded with { Parameters = QueryParameters.Parse(parameters) });
        Assert.Empty(result.Diagnostics);
        return result;
    }

    private static IReadOnlyList<IndexRecommendation> Suggestions(DependencyAnalysis analysis) =>
        new IndexRecommender(new IndexSizeEstimator()).Suggest(analysis);

    [Theory]
    [InlineData("Status=1", "Status = (1)", true)]
    [InlineData("1=Status", "Status = (1)", true)]
    [InlineData("Status=2", "Status = (1)", false)]
    [InlineData("Status IN (2,1)", "Status IN ((1),(2))", true)]
    [InlineData("Status = 1", "Status IN (1,2)", true)]
    [InlineData("Status IN (1,@p)", "Status IN (1,2)", false)]
    [InlineData("Status IN (1,3)", "Status IN (1,2)", false)]
    [InlineData("Status=1 OR Status=2", "Status = (1)", false)]
    [InlineData("Status > 3", "Status >= 2", true)]
    [InlineData("Status >= 3", "Status > 3", false)]
    [InlineData("Status=1", "Status IS NOT NULL", true)]
    [InlineData("Status IS NULL", "Status IS NULL", true)]
    [InlineData("Status=1", "Status = 1 AND Code > 0", false)]
    [InlineData("Status=1 AND Code > 0", "Status = 1 AND Code > 0", true)]
    [InlineData("Status=@p", "Status IS NOT NULL", false)]
    [InlineData("Status=@p", "Status=1", false)]
    [InlineData("Status=1", "Status=1 OR Code=2", false)]
    public async Task OnlyProvenConjunctsQualify(string predicate, string definition, bool eligible)
    {
        filter = definition;
        var result = await Analyse($"SELECT Id FROM Orders WHERE {predicate}", "@p = 1");
        var index = result.Query.ResolvedObjects.Values.Single().Indexes.Single(i => i.Name == "Active");
        Assert.Equal(eligible, index.Eligible);
    }

    [Fact]
    public async Task MatchingFilterScansOnlyTheSubsetAndSupportsHints()
    {
        var result = await Analyse("SELECT Id, [Text] FROM Orders WHERE Status=1");
        var costs = new FilterCostsViewModel();
        costs.Load(new(result, []));
        var path = costs.Selected!.Best!.Cost;
        Assert.Equal("Active", path.Index);
        Assert.False(path.Lookup);
        Assert.False(path.Seek);
        Assert.Equal(50, path.RowsRead);
        Assert.Equal(2, path.Pages);
        Assert.Contains("[Active]", new OptimisedSqlGenerator().Generate(result.Query, costs.Plan).Sql);
    }

    [Fact]
    public async Task ParameterImprovesEstimatesWithoutAuthorisingAFilteredIndex()
    {
        var result = await Analyse("SELECT Id FROM Orders WHERE Status=@p", "@p=1");
        var bound = Assert.Single(result.Conditions).Predicates.Single().Bound!;
        Assert.Null(bound.Literal);
        Assert.Equal("@p", bound.ParameterName);
        Assert.Equal("1", bound.ParameterValue);
        var vm = new AccessTabViewModel();
        vm.Load(new(result, []), false);
        Assert.Equal(50, vm.Selected!.EstimatedRows);
        Assert.DoesNotContain(vm.Indexes, i => i.Name == "Active");
        Assert.DoesNotContain(Suggestions(result), s => s.Index.FilterPredicate != null);
        vm.ShowAllIndexes = true;
        Assert.Equal("Unknown", vm.Indexes.Single(i => i.Name == "Active").Seek);
    }

    [Fact]
    public async Task ParameterisedSeekCanUseIndependentLiteralFilter()
    {
        var result = await Analyse("SELECT Id FROM Orders WHERE Status=1 AND Code=@code", "@code=3");
        var vm = new AccessTabViewModel();
        vm.Load(new(result, []), false);
        vm.Selected = vm.Rows.Single(r => r.Columns == "Code");
        var index = Assert.Single(vm.Indexes, i => i.Name == "Active");
        Assert.Equal("Yes", index.Seek);
        Assert.Equal(2d, index.EstimatedPages);
        Assert.All(Suggestions(result), r => Assert.DoesNotContain("@code", r.Index.FilterPredicate ?? ""));
    }

    [Fact]
    public async Task JoinAndSimulationKeepProofOnTheCorrectAlias()
    {
        var result = await Analyse("SELECT a.Id,b.Id FROM Orders a JOIN Orders b ON a.Code=b.Code WHERE b.Status=1 AND a.Status=@p", "@p=1");
        var vm = new AccessTabViewModel();
        vm.Load(new(result, []), true);
        var target = vm.Rows.Single(r => r.Table.Contains(" b "));
        Assert.Equal("Conditional", target.Indexes.Single(i => i.Name == "Active").Seek);
        Assert.Equal("Unknown", vm.Rows.Single(r => r != target).Indexes.Single(i => i.Name == "Active").Seek);
        var filtered = Suggestions(result).Where(r => r.Index.FilterPredicate != null).ToArray();
        Assert.NotEmpty(filtered);
        var simulation = new IndexScenarioOptimiser(new IndexAnalyser()).Evaluate(result, filtered);
        Assert.DoesNotContain(simulation.Costs[new(1)].Paths, p => filtered.Any(f => p.Index == f.Index.Name));
        Assert.Contains(simulation.Costs[new(2)].Paths, p => filtered.Any(f => p.Index == f.Index.Name));
    }

    [Fact]
    public async Task OuterJoinPreservedSideCannotUseOnClauseToEliminateRows()
    {
        var result = await Analyse("SELECT a.Id FROM Orders a LEFT JOIN Orders b ON a.Code=b.Code AND a.Status=1 AND b.Status=1");
        Assert.False(result.Query.ResolvedObjects[new(1)].Indexes.Single(i => i.Name == "Active").Eligible);
        Assert.True(result.Query.ResolvedObjects[new(2)].Indexes.Single(i => i.Name == "Active").Eligible);
    }

    [Fact]
    public async Task JoinHistogramUsesParameterWithoutReportingItAsALiteral()
    {
        var result = await Analyse("SELECT a.Id,b.Id FROM Orders a JOIN Orders b ON a.Id=b.Status WHERE a.Id=@p", "@p=1");
        var vm = new FilterCostsViewModel();
        vm.Load(new(result, []));
        var probe = vm.Plan.Steps.Last().Calculation!;
        Assert.Equal(50, probe.RowsPerProbe);
        Assert.Equal("@p", probe.ParameterName);
        Assert.Null(probe.Literal);
    }

    [Fact]
    public async Task CombinedFilterLeavesJoinKeyAndExcludesParameterizedTerms()
    {
        var result = await Analyse("SELECT a.Id FROM Orders a JOIN Orders b ON a.Id=b.Id WHERE b.Status=1 AND b.Code=3 AND a.Code=@code", "@code=NULL");
        var candidate = Assert.Single(Suggestions(result), s => s.Index.FilterPredicate != null);
        Assert.Equal("[Status] = 1 AND [Code] = 3", candidate.Index.FilterPredicate);
        Assert.Equal("Id", candidate.Index.OrderedKeys.Single().Column);
        Assert.Empty(candidate.Index.IncludedColumns);
        Assert.EndsWith("WHERE [Status] = 1 AND [Code] = 3;", new IndexScriptGenerator().Generate(candidate));
        var simulation = new IndexScenarioOptimiser(new IndexAnalyser()).Evaluate(result, [candidate]);
        Assert.DoesNotContain(simulation.Costs[new(1)].Paths, p => p.Index == candidate.Index.Name);
        Assert.Contains(simulation.Costs[new(2)].Paths, p => p.Index == candidate.Index.Name);
    }

    [Fact]
    public void NullParameterIsDistinctFromQuotedText()
    {
        var parameters = QueryParameters.Parse("@head = nUlL\n@label = 'NULL'");
        Assert.Same(DBNull.Value, parameters.Values.Single(p => p.Key == "@head").Value);
        Assert.Null(parameters.Estimate("@head"));
        Assert.Equal("NULL", parameters.Estimate("@label"));
    }

    [Fact]
    public void LeadingDeclarationsAreDefaultsAndEditorOverridesWin()
    {
        const string query = "DECLARE @head int=NULL, @client int=7; DECLARE @day int=-2; SELECT ISNULL(@head,@client), @day";
        var parsed = QueryInputs.Read(query, QueryParameters.Parse("@CLIENT = 8"));
        Assert.StartsWith("SELECT", parsed.Sql);
        Assert.Same(DBNull.Value, parsed.Parameters.Values.Single(p => p.Key == "@head").Value);
        Assert.Equal("8", parsed.Parameters.Estimate("@client"));
        Assert.Equal("-2", parsed.Parameters.Estimate("@day"));
        Assert.Throws<FormatException>(() => QueryInputs.Read("DECLARE @n int=ABS(4); SELECT @n", QueryParameters.Empty));
    }

    [LocalDbFact]
    public async Task ComparisonBindsDeclaredAndEnteredNullAsInt()
    {
        var service = new SqlQueryComparisonService();
        const string sql = "SELECT 1 WHERE ISNULL(@head, 123456)=123456 AND @client=7";
        var server = new ServerConnection(@"(localdb)\MSSQLLocalDB");
        var declared = await service.CompareAsync(server, "tempdb", "DECLARE @head int=NULL, @client int=7; " + sql, sql, default);
        var entered = await service.CompareAsync(server with { Parameters = QueryParameters.Parse("@head=NULL\n@client=7") },
            "tempdb", sql, sql, default);
        foreach (var result in new[] { declared, entered })
        {
            Assert.Equal(1, result.Original.Rows);
            Assert.Equal(1, result.Optimised.Rows);
        }
    }

    [Fact]
    public async Task RecommendationUsesSubsetAndEscapesStrings()
    {
        filter = "Status=9";
        var result = await Analyse("SELECT Id FROM Orders WHERE Status=1 AND Code=@p", "@p=5");
        var candidate = Assert.Single(Suggestions(result), s => s.Index.FilterPredicate != null);
        Assert.Equal(50, candidate.Size.Rows);
        Assert.Equal("Code", candidate.Index.OrderedKeys.Single().Column);
        Assert.Contains("WHERE [Status] = 1", new IndexScriptGenerator().Generate(candidate));
        var strings = await Analyse("SELECT Id FROM Orders WHERE [Text]=N'O''Neil'");
        Assert.Contains(Suggestions(strings), s => s.Index.FilterPredicate == "[Text] = N'O''Neil'");
    }

    [Theory]
    [InlineData("@p = 1; SELECT 1")]
    [InlineData("@p = 1\n@P = 2")]
    [InlineData("@@p = 2")]
    [InlineData("@p = GETDATE()")]
    public void RejectsInvalidInputs(string text) => Assert.Throws<FormatException>(() => QueryParameters.Parse(text));

    [LocalDbFact]
    public async Task SqlServerAcceptsTheFilteredHintAndKeepsTheSeekParameter()
    {
        var server = new ServerConnection(@"(localdb)\MSSQLLocalDB")
            { Parameters = QueryParameters.Parse("@code=3"), SampleIndexSizes = false };
        var name = "Filtered" + Guid.NewGuid().ToString("N");
        var factory = SqlDatabaseBrowser.Factory(server, "tempdb");
        using var scope = new System.Transactions.TransactionScope(System.Transactions.TransactionScopeAsyncFlowOption.Enabled);
        await using (var connection = await factory.OpenAsync())
        {
            await using var command = connection.CreateCommand();
            command.CommandText = $"""
                CREATE TABLE dbo.[{name}] (Id int IDENTITY PRIMARY KEY, Code int, Active int, Padding char(500));
                WITH d(n) AS (SELECT n FROM (VALUES(1),(2),(3),(4),(5),(6),(7),(8),(9),(10)) t(n))
                INSERT dbo.[{name}] (Code, Active, Padding)
                SELECT a.n, CASE WHEN b.n=1 THEN 1 ELSE 0 END, 'x' FROM d a CROSS JOIN d b CROSS JOIN d c;
                CREATE INDEX IX_Active ON dbo.[{name}] (Code) WHERE Active=1;
                UPDATE STATISTICS dbo.[{name}] IX_Active WITH FULLSCAN;
                """;
            await command.ExecuteNonQueryAsync();
        }
        var service = new DependencyService(new SqlDatabaseBrowser(), new ScriptDomQueryParser(), new ScriptDomDependencyAnalyser());
        var query = $"SELECT Id FROM dbo.[{name}] WHERE Active=1 AND Code=@code";
        var report = await service.AnalyseAsync(server, "tempdb", query, default);
        var costs = new FilterCostsViewModel();
        costs.Load(report);
        var preview = new OptimisedSqlGenerator().Generate(report.Analysis!.Query, costs.Plan);
        Assert.Contains("[IX_Active]", preview.Sql);
        Assert.Contains("@code", preview.Sql);
        await using var db = await factory.OpenAsync();
        await using var cmd = db.CreateCommand();
        cmd.CommandText = preview.Sql;
        var parameter = cmd.CreateParameter();
        parameter.ParameterName = "@code";
        parameter.Value = 3;
        cmd.Parameters.Add(parameter);
        await using var reader = await cmd.ExecuteReaderAsync();
        int rows = 0;
        while (await reader.ReadAsync()) rows++;
        Assert.Equal(10, rows);
    }

    [LocalDbFact]
    public async Task ComparisonBindsValuesWithoutReplacingSql()
    {
        var server = new ServerConnection(@"(localdb)\MSSQLLocalDB", false)
            { Parameters = QueryParameters.Parse("@n=2\n@name=N'O''Neil'") };
        const string sql = "SELECT @name WHERE @n=2 AND @name=N'O''Neil'";
        var result = await new SqlQueryComparisonService().CompareAsync(server, "tempdb", sql, sql, default);
        Assert.Equal(1, result.Original.Rows);
        Assert.Equal(1, result.Optimised.Rows);
    }
}
