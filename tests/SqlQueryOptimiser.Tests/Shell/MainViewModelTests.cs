using SqlQueryOptimiser.Core;
using SqlQueryOptimiser.Core.Analysis;
using SqlQueryOptimiser.Infrastructure;
using SqlQueryOptimiser.ViewModels;

namespace SqlQueryOptimiser.Tests;

public class MainViewModelTests
{
    private readonly Services services = new();
    private MainViewModel Create() => new(services, services, services);

    private async Task<MainViewModel> Ready()
    {
        var vm = Create();
        vm.Server = "server";
        await vm.ConnectCommand.ExecuteAsync();
        vm.Query = "SELECT Id, City FROM People";
        return vm;
    }

    [Fact]
    public async Task ConnectEnablesAnalysisOnlyWithDatabaseAndSql()
    {
        var vm = Create();
        vm.Server = " ";
        Assert.False(vm.ConnectCommand.CanExecute(null));
        vm.Server = "server";
        await vm.ConnectCommand.ExecuteAsync();
        Assert.Equal(["Sales", "Archive"], vm.Databases);
        Assert.Equal("Sales", vm.Database);
        Assert.False(vm.AnalyseCommand.CanExecute(null));
        vm.Query = "SELECT 1";
        vm.Database = "Archive";
        Assert.True(vm.AnalyseCommand.CanExecute(null));
        await vm.AnalyseCommand.ExecuteAsync();
        Assert.Equal(("server", "Archive", "SELECT 1"), services.Request);
    }

    [Fact]
    public async Task ColumnRolesSelectionAndIndexDetailsFollowOccurrence()
    {
        var vm = await Ready();
        await vm.AnalyseCommand.ExecuteAsync();
        Assert.Equal(3, vm.Columns.Count);
        Assert.Same(vm.Columns[0], vm.SelectedColumn);
        var id = vm.Columns[0];
        Assert.Equal("dbo.People", id.Table);
        Assert.True(id.Project && id.Join && id.Indexed);
        Assert.False(id.Filter);
        Assert.True(vm.Columns[1].Filter);
        Assert.Equal("No", vm.Indexes[0].Covering);
        Assert.Equal("City", vm.Indexes[0].Missing);
        Assert.Equal(12345, vm.Indexes[0].ApproximateRows);
        Assert.Equal(1572864, vm.Indexes[0].UsedBytes);
        Assert.Equal($"{1.5:N2} MiB", vm.Indexes[0].Size);
        Assert.Null(vm.Indexes[1].ApproximateRows);
        Assert.Equal("—", vm.Indexes[1].Size);
        Assert.Equal("Conditional", vm.Indexes[0].Seek);
        Assert.Contains("join order", vm.Indexes[0].SeekReason);
        Assert.Equal("Not assessed", vm.Indexes[1].Covering);
        Assert.Equal("Conditional", id.Seek);
        Assert.Equal("Seek + RID lookup (conditional)", vm.Indexes[0].State);
        Assert.Equal("—", vm.Indexes[1].State);
        vm.SelectedColumn = vm.Columns[1];
        Assert.Equal("No", vm.Indexes[0].Seek);
        Assert.Contains("City", vm.Indexes[0].SeekReason);
        var changes = new List<string?>();
        vm.PropertyChanged += (_, e) => changes.Add(e.PropertyName);
        vm.SelectedColumn = vm.Columns[2];
        Assert.Contains(nameof(vm.Indexes), changes);
        Assert.Equal("Yes", vm.Indexes[0].Covering);
        Assert.Equal("", vm.Indexes[0].Missing);
        Assert.Contains("#2", vm.IndexTitle);
    }

    [Fact]
    public async Task SearchKeepsWholeTableCoverageAndClearsSelectionWhenEmpty()
    {
        var vm = await Ready();
        await vm.AnalyseCommand.ExecuteAsync();
        vm.Search = "city";
        Assert.Single(vm.Columns);
        Assert.Equal("No", vm.Indexes[0].Covering);
        vm.Search = "unknown";
        Assert.Null(vm.SelectedColumn);
        Assert.Empty(vm.Indexes);
        vm.Search = "";
        Assert.Equal(3, vm.Columns.Count);
    }

    [Theory]
    [InlineData("server")]
    [InlineData("database")]
    [InlineData("query")]
    public async Task EditingInputsInvalidatesPreviousResults(string input)
    {
        var vm = await Ready();
        await vm.AnalyseCommand.ExecuteAsync();
        if (input == "server") vm.Server = "new server";
        if (input == "database") vm.Database = "Archive";
        if (input == "query") vm.Query = "SELECT 2";
        Assert.Empty(vm.Columns);
        Assert.Empty(vm.Indexes);
        Assert.Null(vm.SelectedColumn);
        if (input == "server")
        {
            Assert.Empty(vm.Databases);
            Assert.False(vm.AnalyseCommand.CanExecute(null));
        }
    }

    [Fact]
    public async Task ConnectionFailureClearsPreviousDatabaseAndAllowsRetry()
    {
        var vm = await Ready();
        services.FailConnection = true;
        await vm.ConnectCommand.ExecuteAsync();
        Assert.Contains("Unavailable", vm.Diagnostics);
        Assert.Null(vm.Database);
        Assert.Empty(vm.Databases);
        Assert.True(vm.ConnectCommand.CanExecute(null));
        Assert.False(vm.AnalyseCommand.CanExecute(null));
    }

    [Fact]
    public async Task SyntaxErrorsAndIncompleteResultsAreVisible()
    {
        var vm = await Ready();
        services.Report = new(null, [new(DiagnosticSeverity.Error, "Bad syntax")]);
        await vm.AnalyseCommand.ExecuteAsync();
        Assert.Contains("Bad syntax", vm.Diagnostics);
        Assert.Empty(vm.Columns);
        services.Report = Sample() with { Diagnostics = [new(DiagnosticSeverity.Warning, "Incomplete")] };
        await vm.AnalyseCommand.ExecuteAsync();
        Assert.Contains("Incomplete", vm.Diagnostics);
        Assert.All(vm.Indexes, i => Assert.Equal("Not assessed", i.Covering));
    }

    [Fact]
    public async Task BusyCommandsCannotOverlapAndCanBeCancelled()
    {
        var vm = await Ready();
        services.Wait = true;
        var pending = vm.AnalyseCommand.ExecuteAsync();
        Assert.True(vm.IsBusy);
        Assert.False(vm.ConnectCommand.CanExecute(null));
        await vm.AnalyseCommand.ExecuteAsync();
        Assert.Equal(1, services.Calls);
        await vm.CancelCommand.ExecuteAsync();
        await pending;
        Assert.Equal("Cancelled.", vm.Status);
        Assert.True(vm.IsIdle);
        Assert.True(vm.AnalyseCommand.CanExecute(null));
    }

    [Fact]
    public async Task FileLoadUpdatesEditorAndClearsResults()
    {
        var vm = await Ready();
        await vm.AnalyseCommand.ExecuteAsync();
        await vm.LoadAsync("query.sql");
        Assert.Equal("SELECT 42", vm.Query);
        Assert.Empty(vm.Columns);
    }

    [Theory]
    [InlineData(0L, "0 B")]
    [InlineData(8192L, "8 KiB")]
    [InlineData(1048576L, "MiB")]
    [InlineData(1073741824L, "GiB")]
    [InlineData(1099511627776L, "TiB")]
    public void IndexSizesUseBinaryUnits(long bytes, string suffix)
    {
        var row = new IndexRow("IX", "", "", "", "", "", "", "", "", 0, bytes);
        Assert.EndsWith(suffix, row.Size);
    }

    [Fact]
    public async Task NonclusteredIndexesShowOnlyAdditionalClusteredKeys()
    {
        var report = Sample();
        var query = report.Analysis!.Query;
        var table = query.ResolvedObjects[new(1)];
        var clustered = new IndexMetadata("PK", "CLUSTERED", true,
            [new("Id"), new("City")], [], null, false, 100, 81920, 7, 3);
        var modified = table with { Indexes = [clustered, table.Indexes[0], table.Indexes[1]] };
        var objects = query.ResolvedObjects.ToDictionary(k => k.Key, v => modified);
        services.Report = report with { Analysis = report.Analysis with { Query = query with { ResolvedObjects = objects } } };
        var vm = await Ready();
        Assert.True(vm.CanBenchmark);
        await vm.AnalyseCommand.ExecuteAsync();
        Assert.True(vm.Indexes[0].IsUnique);
        Assert.Equal(7, vm.Indexes[0].LeafPages);
        Assert.Equal(1, vm.Indexes[0].IntermediateLevels);
        Assert.Equal(3, vm.Indexes[0].Depth);
        Assert.Equal("", vm.Indexes[0].Included);
        Assert.False(vm.Indexes[1].IsUnique);
        Assert.Equal("City (implicit)", vm.Indexes[1].Included);
        vm.Server = "different";
        Assert.False(vm.CanBenchmark);
    }

    [Theory]
    [InlineData(true, true, "Seek")]
    [InlineData(true, false, "Seek + Key lookup")]
    [InlineData(false, true, "Scan")]
    [InlineData(false, false, "Scan + Key lookup")]
    public async Task AccessStateUsesWholeQueryWhileSeekFollowsSelection(bool seek, bool cover, string expected)
    {
        var report = Sample();
        var query = report.Analysis!.Query;
        var table = query.ResolvedObjects[new(1)];
        var index = table.Indexes[0] with { IncludedColumns = cover ? ["City"] : [] };
        var clustered = new IndexMetadata("PK", "CLUSTERED", true, [new("Id")], [], null, false);
        table = table with { Indexes = [index, clustered] };
        var objects = query.ResolvedObjects.ToDictionary(k => k.Key, v => table);
        RequiredColumn[] columns = [
            new("Id", new HashSet<ColumnUse> { ColumnUse.Filter }),
            new("City", new HashSet<ColumnUse> { ColumnUse.Projection })];
        var predicate = new ColumnPredicate("Id", seek ? PredicateKind.Equality : PredicateKind.NonSargable, "test");
        var dependency = new ObjectDependency(new(1), columns, CoveringIndexes.Find(table, columns, StringComparer.Ordinal))
        {
            Seeks = table.Indexes.ToDictionary(i => i.Name, i => new IndexAnalyser().Assess(i, columns, [predicate], true))
        };
        services.Report = report with { Analysis = report.Analysis with
            { Query = query with { ResolvedObjects = objects }, Dependencies = [dependency] } };
        var vm = await Ready();
        await vm.AnalyseCommand.ExecuteAsync();
        Assert.Equal(seek && !cover, vm.Indexes[0].CanEstimate);
        Assert.Equal(expected, vm.Indexes[0].State);
        Assert.Equal(seek ? "Yes" : "No", vm.Columns[0].Seek);
        vm.SelectedColumn = vm.Columns[1];
        Assert.Equal("N/A", vm.Columns[1].Seek);
        Assert.Equal("N/A", vm.Indexes[0].Seek);
        Assert.Equal(expected, vm.Indexes[0].State);
    }

    private static DependencyReport Sample()
    {
        var name = new ObjectName("People", "dbo");
        var table = new ObjectMetadata(name, ObjectKind.Table, [new("Id", "int", false), new("City", "varchar(30)", true)],
            [new("IX", "NONCLUSTERED", false, [new("Id")], [], null, false, 12345, 1572864),
             new("Off", "NONCLUSTERED", false, [new("City")], [], null, true)], null, 100);
        var parsed = new ParsedQuery("", [new(new(1), name, "p"), new(new(2), name, "m")]);
        var expanded = new ExpandedQuery(parsed, "", parsed.References,
            new Dictionary<ReferenceId, ObjectMetadata> { [new(1)] = table, [new(2)] = table }, []);
        var id = new RequiredColumn("Id", new HashSet<ColumnUse> { ColumnUse.Projection, ColumnUse.Join });
        var city = new RequiredColumn("City", new HashSet<ColumnUse> { ColumnUse.Filter });
        return new(new(expanded, [new(new(1), [id, city], []) { Seeks = new Dictionary<string, SeekAssessment>
            {
                ["IX"] = new(SeekPotential.Conditional, "Id: join equality. Depends on join order and algorithm.")
                { KeyPotential = new Dictionary<string, SeekPotential> { ["Id"] = SeekPotential.Conditional } },
                ["Off"] = new(SeekPotential.No, "Index is disabled.")
            } }, new(new(2), [id], ["IX"])], []), []);
    }

    [Fact]
    public async Task TrustAppliesToDiscoveryAndAnalysisAndResetsForAnotherServer()
    {
        var vm = await Ready();
        Assert.False(vm.TrustServerCertificate);
        Assert.False(services.Discovery!.TrustServerCertificate);
        vm.TrustServerCertificate = true;
        Assert.Null(vm.Database);
        Assert.Empty(vm.Databases);
        Assert.False(vm.AnalyseCommand.CanExecute(null));
        await vm.ConnectCommand.ExecuteAsync();
        await vm.AnalyseCommand.ExecuteAsync();
        Assert.Equal(new ServerConnection("server", true), services.Discovery);
        Assert.Equal(services.Discovery, services.AnalysisServer);
        vm.Server = "another";
        Assert.False(vm.TrustServerCertificate);
        Assert.Empty(vm.Columns);
        Assert.Empty(vm.Databases);
    }

    [Fact]
    public async Task TurningOffTrustRequiresReconnection()
    {
        var vm = await Ready();
        vm.TrustServerCertificate = true;
        await vm.ConnectCommand.ExecuteAsync();
        vm.TrustServerCertificate = false;
        Assert.Null(vm.Database);
        await vm.ConnectCommand.ExecuteAsync();
        Assert.False(services.Discovery!.TrustServerCertificate);
    }

    private static DependencyReport PreviewReport()
    {
        var parsed = new ParsedQuery("SELECT * FROM dbo.V", []);
        var expanded = new ExpandedQuery(parsed, "SELECT * FROM (SELECT 1 AS Id) AS V", [],
            new Dictionary<ReferenceId, ObjectMetadata>(), []);
        return new(new(expanded, [], []), []);
    }

    [Fact]
    public async Task PreviewUsesReportWithoutEditingOriginal()
    {
        services.Report = PreviewReport();
        var vm = await Ready();
        var editor = vm.Query;
        await vm.AnalyseCommand.ExecuteAsync();
        Assert.Equal(services.Report.Analysis!.Query.ExpandedSql, vm.ExpandedSql);
        Assert.Equal(editor, vm.Query);
        Assert.Equal(1, services.Calls);
    }

    [Theory]
    [InlineData("query")]
    [InlineData("database")]
    [InlineData("server")]
    [InlineData("parse failure")]
    public async Task ClearsPreviewEvenWhenGridWasEmpty(string change)
    {
        services.Report = PreviewReport();
        var vm = await Ready();
        await vm.AnalyseCommand.ExecuteAsync();
        Assert.Empty(vm.Columns);
        Assert.NotEmpty(vm.ExpandedSql);
        var changes = new List<string?>();
        vm.PropertyChanged += (_, e) => changes.Add(e.PropertyName);
        switch (change)
        {
            case "query": vm.Query = "SELECT 2"; break;
            case "database": vm.Database = "Archive"; break;
            case "server": vm.Server = "other"; break;
            default:
                services.Report = new(null, [new(DiagnosticSeverity.Error, "Syntax error")]);
                await vm.AnalyseCommand.ExecuteAsync();
                break;
        }
        Assert.Empty(vm.ExpandedSql);
        Assert.Contains(nameof(vm.ExpandedSql), changes);
    }

    [Fact]
    public async Task ComparisonRunsOnlyOnRequestAndResetsAfterEditing()
    {
        const string sql = "SELECT a.Notes,b.Notes FROM Orders a JOIN Orders b ON a.Id=b.Id WHERE b.Id=3";
        var parsed = new ScriptDomQueryParser().Parse(sql);
        var expanded = await new ScriptDomQueryExpander(new AccessTabTests()).ExpandAsync(parsed.Query!);
        services.Report = new(new ScriptDomDependencyAnalyser().Analyse(expanded), []);
        var vm = new MainViewModel(services, services, services, new OptimisedSqlGenerator(), services);
        vm.Server = "server";
        await vm.ConnectCommand.ExecuteAsync();
        vm.Query = sql;
        Assert.False(vm.CompareCommand.CanExecute(null));
        await vm.AnalyseCommand.ExecuteAsync();
        Assert.Null(services.Compared);
        Assert.True(vm.CompareCommand.CanExecute(null));
        await vm.CompareCommand.ExecuteAsync();
        Assert.Equal(("Sales", sql, vm.OptimisedSql.Sql), services.Compared!.Value);
        Assert.Equal(2, vm.Comparison!.Reads.Count);
        Assert.Equal(vm.FilterCosts.Plan.Pages, vm.Comparison.Reads[1].Estimated);
        services.Wait = true;
        var pending = vm.CompareCommand.ExecuteAsync();
        Assert.Null(vm.Comparison);
        Assert.False(vm.CompareCommand.CanExecute(null));
        Assert.False(vm.AnalyseCommand.CanExecute(null));
        vm.Cancel();
        await pending;
        Assert.Equal("Cancelled.", vm.Status);
        Assert.True(vm.CompareCommand.CanExecute(null));
        services.Wait = false;
        await vm.CompareCommand.ExecuteAsync();
        vm.Query = "SELECT 1";
        Assert.False(vm.CompareCommand.CanExecute(null));
        Assert.Null(vm.Comparison);
    }

    [Fact]
    public async Task OptimisedPreviewFollowsPlanAndClearsWhenSqlChanges()
    {
        const string sql = "SELECT a.Notes,b.Notes FROM Orders a JOIN Buyers b ON a.Id=b.Id WHERE b.Id=3";
        var parsed = new ScriptDomQueryParser().Parse(sql);
        var expanded = await new ScriptDomQueryExpander(new AccessTabTests()).ExpandAsync(parsed.Query!);
        services.Report = new(new ScriptDomDependencyAnalyser().Analyse(expanded), []);
        var vm = new MainViewModel(services, services, services, new OptimisedSqlGenerator());
        vm.Server = "server";
        await vm.ConnectCommand.ExecuteAsync();
        vm.Query = sql;
        await vm.AnalyseCommand.ExecuteAsync();
        Assert.Equal(sql, vm.Query);
        Assert.Contains("LOOP JOIN", vm.OptimisedSql.Sql);
        var rewritten = new ScriptDomQueryParser().Parse(vm.OptimisedSql.Sql);
        Assert.Equal(["b", "a"], rewritten.Query!.References.Select(r => r.Alias));
        vm.Query = "SELECT 1";
        Assert.Empty(vm.OptimisedSql.Sql);
    }

    [Fact]
    public async Task ConstantQueryDisplaysPreviewWithoutObjects()
    {
        var query = new ExpandedQuery(new("SELECT 1", []), "SELECT 1", [], new Dictionary<ReferenceId, ObjectMetadata>(), []);
        services.Report = new(new(query, [], []), []);
        var vm = await Ready();
        await vm.AnalyseCommand.ExecuteAsync();
        Assert.Equal("SELECT 1", vm.ExpandedSql);
    }

    private sealed class Services : IQueryFileReader, IDatabaseBrowser, IDependencyService, IQueryComparisonService
    {
        public (string Database, string Original, string Optimised)? Compared { get; private set; }
        public async Task<QueryComparison> CompareAsync(ServerConnection server, string database, string original,
            string optimised, CancellationToken token)
        {
            Compared = (database, original, optimised);
            if (Wait) await Task.Delay(Timeout.Infinite, token);
            var sample = new QueryMeasurement(1, 0, 1, new Dictionary<string, long> { ["Orders"] = 4 });
            return new(sample, sample);
        }
        public ServerConnection? Discovery { get; private set; }
        public ServerConnection? AnalysisServer { get; private set; }
        public bool FailConnection { get; set; }
        public bool Wait { get; set; }
        public int Calls { get; private set; }
        public (string, string, string) Request { get; private set; }
        public DependencyReport Report { get; set; } = Sample();
        public Task<string> ReadAsync(string path, CancellationToken cancellationToken) => Task.FromResult("SELECT 42");
        public IObjectCatalog GetCatalog(ServerConnection server, string database) => throw new NotSupportedException();
        public Task<IReadOnlyList<string>> ListAsync(ServerConnection server, CancellationToken token)
        {
            Discovery = server;
            return FailConnection ? throw new InvalidOperationException("Unavailable") :
                Task.FromResult<IReadOnlyList<string>>(["Sales", "Archive"]);
        }
        public async Task<DependencyReport> AnalyseAsync(ServerConnection server, string database, string sql, CancellationToken token)
        {
            Calls++;
            AnalysisServer = server;
            Request = (server.Name, database, sql);
            if (Wait) await Task.Delay(Timeout.Infinite, token);
            return Report;
        }
    }
}
