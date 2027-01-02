using SqlQueryOptimiser.Core.Analysis;
using SqlQueryOptimiser.Infrastructure;

namespace SqlQueryOptimiser.Tests;

public class IndexAnalyserTests : IObjectCatalog
{
    private static readonly IndexMetadata Composite = new("ByCustomer", "NONCLUSTERED", false,
        [new("CustomerId"), new("OrderDate"), new("Amount")], ["Notes"], null, false);

    public Task<ObjectMetadata?> FindAsync(ObjectName name, CancellationToken cancellationToken = default)
    {
        ObjectMetadata metadata = name.Name == "Summary"
            ? new(name, ObjectKind.View, [new("Buyer", "int", false)], [],
                "CREATE VIEW dbo.Summary AS SELECT CustomerId AS Buyer FROM dbo.Orders", null)
            : new(name, ObjectKind.Table, [new("CustomerId", "int", false), new("OrderDate", "date", false),
                new("Amount", "int", false), new("Notes", "varchar(50)", true)],
                [Composite with { IsUnique = true, AverageRowsPerLeadingValue = 12,
                    Histogram = [new(null, 5, 0, 0, 0), new(1, 12, 0, 0, 0), new(11, 30, 90, 9, 10)] }, Composite with { Name = "ByNotes", OrderedKeys = [new("Notes")], IncludedColumns = [] },
                Composite with { Name = "ByDate", OrderedKeys = [new("OrderDate")] }], null, 100);
        return Task.FromResult<ObjectMetadata?>(metadata);
    }

    [Theory]
    [InlineData("CustomerId = 1", 12L, false)]
    [InlineData("CustomerId = 1 AND OrderDate = @d AND Amount = 2", 1L, true)]
    [InlineData("CustomerId IN (1, 2)", 22L, false)]
    [InlineData("CustomerId IN (1, 2, 1)", 22L, false)]
    [InlineData("CustomerId = 1 OR 2 = CustomerId", 22L, false)]
    [InlineData("(CustomerId = 1 OR CustomerId = 11) OR CustomerId = 2", 52L, false)]
    [InlineData("CustomerId IN (1, 2) OR CustomerId = 1", 22L, false)]
    [InlineData("CustomerId > 1", 120L, false)]
    [InlineData("CustomerId = 11", 30L, false)]
    [InlineData("CustomerId = 4", 10L, false)]
    [InlineData("CustomerId = @id", 12L, false)]
    [InlineData("CustomerId < @id", 60L, false)]
    [InlineData("CustomerId BETWEEN @start AND @end", 56L, false)]
    [InlineData("CustomerId BETWEEN 11 AND @end", 21L, false)]
    [InlineData("11 <= CustomerId", 30L, false)]
    [InlineData("CustomerId < 11", 102L, false)]
    [InlineData("CustomerId BETWEEN 1 AND 6", 62L, false)]
    [InlineData("CustomerId > 1 AND CustomerId < 11", 90L, false)]
    [InlineData("CustomerId < -1", 0L, false)]
    public async Task EstimatesSeekRows(string predicate, long? expected, bool unique)
    {
        var result = await Analyse($"SELECT CustomerId FROM dbo.Orders WHERE {predicate}");
        var assessment = Assert.Single(result.Dependencies).Seeks["ByCustomer"];
        Assert.Equal(expected, assessment.EstimatedRows);
        Assert.Equal(unique, assessment.UniquePoint);
    }

    [Fact]
    public void EstimatesDateRangesAndExactTextBoundaries()
    {
        var analyser = new IndexAnalyser();
        var index = Composite with
        {
            Histogram = [new(new DateTime(2026, 1, 1), 8, 0, 0, 0),
                         new(new DateTime(2026, 1, 11), 12, 90, 9, 10)]
        };
        var date = new ColumnPredicate("CustomerId", PredicateKind.Range, "range", new(BoundKind.Less, "2026-01-06"));
        Assert.Equal(48L, analyser.Assess(index, [], [date], true).EstimatedRows);

        index = index with { Histogram = [new("Blue", 25, 0, 0, 0), new("Red", 50, 10, 2, 5)] };
        var text = new ColumnPredicate("CustomerId", PredicateKind.Equality, "equality", new(BoundKind.Equal, "Red"));
        Assert.Equal(50L, analyser.Assess(index, [], [text], true).EstimatedRows);
        Assert.Null(analyser.Assess(index, [], [date], true).EstimatedRows);
    }

    private async Task<DependencyAnalysis> Analyse(string sql)
    {
        var parsed = new ScriptDomQueryParser().Parse(sql);
        Assert.Empty(parsed.Diagnostics);
        var expanded = await new ScriptDomQueryExpander(this).ExpandAsync(parsed.Query!);
        Assert.Empty(expanded.Diagnostics);
        return new ScriptDomDependencyAnalyser().Analyse(expanded);
    }

    [Theory]
    [InlineData("CustomerId = 42", "ByCustomer", SeekPotential.Yes, "equality")]
    [InlineData("@id = (CustomerId)", "ByCustomer", SeekPotential.Yes, "equality")]
    [InlineData("CustomerId IN (1, 2, @x)", "ByCustomer", SeekPotential.Yes, "IN")]
    [InlineData("CustomerId BETWEEN 2 AND 4", "ByCustomer", SeekPotential.Yes, "BETWEEN")]
    [InlineData("CustomerId IS NULL", "ByCustomer", SeekPotential.Yes, "IS NULL")]
    [InlineData("Notes IS NOT NULL", "ByNotes", SeekPotential.Yes, "IS NOT NULL")]
    [InlineData("OrderDate >= @d", "ByCustomer", SeekPotential.No, "Leading key CustomerId")]
    [InlineData("Notes = 'x'", "ByCustomer", SeekPotential.No, "no search predicate")]
    [InlineData("CustomerId + 1 = 5", "ByCustomer", SeekPotential.No, "arithmetic")]
    [InlineData("YEAR(OrderDate) = 2026", "ByDate", SeekPotential.No, "YEAR")]
    [InlineData("CustomerId = Amount", "ByCustomer", SeekPotential.No, "same row")]
    [InlineData("Notes LIKE 'abc%'", "ByNotes", SeekPotential.Yes, "prefix")]
    [InlineData("Notes LIKE '%abc'", "ByNotes", SeekPotential.No, "wildcard")]
    [InlineData("Notes LIKE '_bc'", "ByNotes", SeekPotential.No, "wildcard")]
    [InlineData("Notes LIKE @pattern", "ByNotes", SeekPotential.Unknown, "pattern")]
    [InlineData("CustomerId = 1 OR Amount = 5", "ByCustomer", SeekPotential.Unknown, "OR")]
    [InlineData("CustomerId = 1 OR CustomerId > 5", "ByCustomer", SeekPotential.Unknown, "OR")]
    [InlineData("CAST(CustomerId AS varchar(20)) = '1'", "ByCustomer", SeekPotential.Unknown, "conversion")]
    [InlineData("CustomerId = 1 AND ABS(CustomerId) = 1", "ByCustomer", SeekPotential.Yes, "equality")]
    public async Task ClassifiesPredicateShapes(string predicate, string index, SeekPotential expected, string reason)
    {
        var result = await Analyse($"SELECT * FROM dbo.Orders WHERE {predicate}");
        Assert.Empty(result.Diagnostics);
        var assessment = Assert.Single(result.Dependencies).Seeks[index];
        Assert.Equal(expected, assessment.Potential);
        Assert.Contains(reason, assessment.Reason);
    }

    [Fact]
    public async Task NonSargableSecondKeyDoesNotInvalidateFirst()
    {
        var result = await Analyse("SELECT Amount FROM Orders WHERE CustomerId=@id AND YEAR(OrderDate)=2025");
        var assessment = Assert.Single(result.Dependencies).Seeks["ByCustomer"];
        Assert.Equal(SeekPotential.Yes, assessment.Potential);
        Assert.Contains("Prefix stops at OrderDate", assessment.Reason);
        Assert.Contains("YEAR", assessment.Reason);
    }

    [Fact]
    public async Task PredicateOutsideTopDoesNotGuaranteeSeek()
    {
        var result = await Analyse("SELECT * FROM (SELECT TOP 5 CustomerId FROM Orders ORDER BY Amount) t WHERE t.CustomerId=7");
        Assert.Equal(SeekPotential.Unknown, Assert.Single(result.Dependencies).Seeks["ByCustomer"].Potential);
    }

    [Fact]
    public async Task CompositePrefixStopsAfterRange()
    {
        var result = await Analyse("SELECT * FROM Orders WHERE CustomerId=42 AND OrderDate>=@d AND Amount=1");
        var assessment = Assert.Single(result.Dependencies).Seeks["ByCustomer"];
        Assert.Equal(SeekPotential.Yes, assessment.Potential);
        Assert.Contains("CustomerId: equality", assessment.Reason);
        Assert.Contains("OrderDate: range", assessment.Reason);
        Assert.Equal(SeekPotential.Yes, assessment.ForColumn("CustomerId"));
        Assert.Equal(SeekPotential.Yes, assessment.ForColumn("OrderDate"));
        Assert.Equal(SeekPotential.No, assessment.ForColumn("Amount"));
        Assert.DoesNotContain("Amount: equality", assessment.Reason);
    }

    [Fact]
    public async Task SelfJoinKeepsPredicatesOnTheirOwnOccurrence()
    {
        var result = await Analyse("SELECT a.Notes FROM Orders a JOIN Orders b ON a.CustomerId=b.CustomerId WHERE a.CustomerId=7");
        Assert.Equal(SeekPotential.Yes, result.Dependencies[0].Seeks["ByCustomer"].Potential);
        var other = result.Dependencies[1].Seeks["ByCustomer"];
        Assert.Equal(SeekPotential.Conditional, other.Potential);
        Assert.Contains("join order", other.Reason);
    }

    [Fact]
    public async Task RenamedViewOutputBindsToBaseKey()
    {
        var result = await Analyse("SELECT Buyer FROM dbo.Summary WHERE Buyer=2");
        Assert.Equal(SeekPotential.Yes, Assert.Single(result.Dependencies).Seeks["ByCustomer"].Potential);
    }

    [Fact]
    public async Task CoverageDoesNotImplySeek()
    {
        var result = await Analyse("SELECT Notes FROM Orders ORDER BY Notes");
        var table = Assert.Single(result.Dependencies);
        Assert.Contains("ByNotes", table.CandidateIndexes);
        Assert.Equal(SeekPotential.No, table.Seeks["ByNotes"].Potential);
    }

    [Fact]
    public async Task AmbiguousBindingsPreventConfidentAssessment()
    {
        var result = await Analyse("SELECT Notes FROM Orders a JOIN Orders b ON a.CustomerId=b.CustomerId");
        Assert.NotEmpty(result.Diagnostics);
        Assert.All(result.Dependencies, d => Assert.Equal(SeekPotential.Unknown, d.Seeks["ByCustomer"].Potential));
    }

    [Fact]
    public void IndexRestrictionsOverrideUsableEquality()
    {
        var analyser = new IndexAnalyser();
        SeekAssessment Assess(IndexMetadata index) =>
            analyser.Assess(index, [], [new("CustomerId", PredicateKind.Equality, "equality")], true);
        Assert.Equal(SeekPotential.No, Assess(Composite with { IsDisabled = true }).Potential);
        Assert.Equal(SeekPotential.Unknown, Assess(Composite with { FilterPredicate = "Amount > 0" }).Potential);
        Assert.Equal(SeekPotential.Unknown, Assess(Composite with { TypeDescription = "XML" }).Potential);
        Assert.Equal(SeekPotential.Unknown, Assess(Composite with { OrderedKeys = [] }).Potential);
    }
}
