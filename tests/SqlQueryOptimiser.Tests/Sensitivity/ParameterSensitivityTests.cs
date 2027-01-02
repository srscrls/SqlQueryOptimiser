using SqlQueryOptimiser.Core;
using SqlQueryOptimiser.Core.Analysis;
using SqlQueryOptimiser.Infrastructure;
using SqlQueryOptimiser.ViewModels;

namespace SqlQueryOptimiser.Tests;

public class ParameterSensitivityTests : IObjectCatalog
{
    private const string Sql = "SELECT t.Amount FROM Trades t WHERE t.Company=@company";
    private readonly ScriptDomDependencyAnalyser analyser = new();
    private bool missing;
    private int lookups;
    public Task<ObjectMetadata?> FindAsync(ObjectName name, CancellationToken cancellationToken = default)
    {
        lookups++;
        var distribution = new IndexMetadata("IX", "NONCLUSTERED", false, [new("Company")], [], null, false,
            10000, null, 40, 2, 100)
        {
            Histogram = missing ? [] : [new(1, 2, 0, 0, 0), new(2, 9000, 0, 0, 0), new(3, 4, 0, 0, 0), new(20, 90, 904, 16, 56.5)],
            Statistics = new(null, 10000, 5000, 0)
        };
        return Task.FromResult<ObjectMetadata?>(new(name, ObjectKind.Table,
            [new("Id", "int", false), new("Company", "int", false), new("Amount", "int", false)],
            [new("PK","CLUSTERED",true,[new("Id")],[],null,false,10000,null,500,3,1),
            distribution,new("Filtered","NONCLUSTERED",false,[new("Company")],["Amount"],"[Company]=(2)",false,9000,null,1,1)],
            null, 10000));
    }

    private async Task<DependencyAnalysis> Analyse(string sql = Sql, string values = "@company=1")
    {
        var parsed = new ScriptDomQueryParser().Parse(sql);
        var expanded = await new ScriptDomQueryExpander(this).ExpandAsync(parsed.Query!);
        return analyser.Analyse(expanded with { Parameters = QueryParameters.Parse(values) });
    }
    private SensitivityReport Compare(DependencyAnalysis a, string extra = "", CancellationToken token = default) =>
        new ParameterSensitivityAnalyser(analyser, new IndexScenarioOptimiser(new IndexAnalyser()))
            .Compare(a, ParameterTarget.Find(a).First(t => t.Name == "@company"), extra, token);

    [Fact]
    public async Task HotValueSwitchesToScanWithoutMakingFilteredIndexEligible()
    {
        var a = await Analyse();
        var result = Compare(a);
        Assert.Equal("Seek + lookup", result.Baseline!.Access);
        var hot = Assert.Single(result.Cases, c => c.Value == "2");
        Assert.Equal("PK", hot.Index);
        Assert.Equal("Scan", hot.Access);
        Assert.True(hot.Changed);
        Assert.Equal(9000, hot.FilterRows);
        Assert.Equal(90, hot.Skew);
        Assert.Contains("Access", hot.Change);
        Assert.Contains("Index", hot.Change);
        Assert.DoesNotContain(result.Cases, c => c.Index == "Filtered");
        Assert.Equal(1, lookups);
        Assert.Equal("1", a.Query.Parameters.Estimate("@company"));
        Assert.Contains("@company", new OptimisedSqlGenerator().Generate(a.Query, hot.Plan).Sql);
    }

    [Fact]
    public async Task HotCompanyChangesJoinMethod()
    {
        var report = Compare(await Analyse("SELECT t.Amount,p.Amount FROM Trades t LEFT JOIN People p ON t.Company=p.Id WHERE t.Company=@company"));
        var hot = Assert.Single(report.Cases, c => c.Value == "2");
        Assert.Equal("Nested loops", report.Baseline!.Operators);
        Assert.Equal("Hash join", hot.Operators);
        Assert.Contains("Join method", hot.Change);
    }

    [Fact]
    public async Task RowChangesAloneDoNotCreateNewVariants()
    {
        var result = Compare(await Analyse(), "1\n2\n2\n4");
        Assert.Single(result.Cases, c => c.Value == "2");
        Assert.Single(result.Cases, c => c.Value == "1");
        var other = Assert.Single(result.Cases, c => c.Value == "3");
        Assert.NotEqual(result.Baseline!.Reads, other.Reads);
        Assert.Equal(1, other.Variant);
        Assert.Contains(result.Cases, c => c.Source == "Range sample");
        Assert.Contains(result.Cases, c => c.Value == "4" && c.Source == "Entered");
    }

    [Fact]
    public async Task FixedSecondParameterLimitsRows()
    {
        var a = await Analyse(Sql + " AND t.Id=@id", "@company=1\n@id=5");
        Assert.Equal(2, ParameterTarget.Find(a).Length);
        var result = Compare(a);
        Assert.All(result.Cases, c => Assert.Equal(1, c.FilterRows));
        Assert.Equal("5", a.Query.Parameters.Estimate("@id"));
    }

    [Fact]
    public async Task ReversingTheBaselineReversesTheComparison()
    {
        var result = Compare(await Analyse(values: "@company=2"));
        Assert.Equal("Scan", result.Baseline!.Access);
        Assert.True(result.Cases.Single(c => c.Value == "1").Changed);
    }

    [Fact]
    public async Task RangePredicatesUseCumulativeHistogramRows()
    {
        var result = Compare(await Analyse(Sql.Replace("=@", "<=@")));
        Assert.Equal(9002, result.Cases.Single(c => c.Value == "2").FilterRows);
        Assert.Contains(result.Cases, c => c.Changed);
    }

    [Fact]
    public async Task CoveringIndexCanKeepTheSamePlanAcrossSkew()
    {
        var result = Compare(await Analyse(Sql.Replace("t.Amount", "t.Id")));
        Assert.Contains(result.Cases, c => c.FilterRows == 9000);
        Assert.All(result.Cases, c => Assert.False(c.Changed));
    }

    [Fact]
    public async Task MissingHistogramStillAcceptsEnteredValues()
    {
        missing = true;
        var result = Compare(await Analyse(), "5\n6");
        Assert.Equal(3, result.Cases.Count);
        Assert.Contains("No leading-key histogram", result.Summary);
        Assert.All(result.Cases, c => Assert.Null(c.Skew));
    }

    [Theory]
    [InlineData("")]
    [InlineData("@company=NULL")]
    public async Task AbsentValuesAreLabelledAsUnknown(string text)
    {
        var result = Compare(await Analyse(values: text));
        Assert.Equal("Unknown estimate", result.Baseline!.Source);
        Assert.Null(result.Baseline.Frequency);
    }

    [Fact]
    public async Task InvalidSampleAndCancellationDoNotChangeParameters()
    {
        var a = await Analyse();
        Assert.Throws<FormatException>(() => Compare(a, "3; SELECT 1"));
        Assert.Throws<FormatException>(() => Compare(a, "NULL"));
        Assert.Throws<OperationCanceledException>(() => Compare(a, token: new(true)));
        Assert.Equal("1", a.Query.Parameters.Estimate("@company"));
    }

    [Fact]
    public async Task LiteralHasNoSensitivityControl()
    {
        Assert.Empty(ParameterTarget.Find(await Analyse(Sql.Replace("@company", "2"))));
    }

    [Fact]
    public async Task ViewModelKeepsBaselineAndClearsStaleScenarios()
    {
        var a = await Analyse();
        var vm = new SensitivityViewModel();
        vm.Reset(new(a, []));
        Assert.Equal("@company", vm.Target!.Name);
        vm.Load(Compare(a));
        vm.ChangesOnly = true;
        Assert.Same(vm.Report.Baseline, vm.Rows[0]);
        Assert.All(vm.Rows.Skip(1), c => Assert.True(c.Changed));
        Assert.True(vm.Selected!.Changed);
        vm.ExtraValues = "3";
        Assert.Empty(vm.Rows);
        vm.Reset(null);
        Assert.Null(vm.Target);
        Assert.Empty(vm.Targets);
    }
}
