using System.ComponentModel;
using System.Runtime.CompilerServices;
using SqlQueryOptimiser.Core;
using SqlQueryOptimiser.Core.Analysis;

namespace SqlQueryOptimiser.ViewModels;

public sealed class MainViewModel : INotifyPropertyChanged
{
    private readonly IQueryFileReader files;
    private readonly IDatabaseBrowser browser;
    private readonly IDependencyService service;
    private readonly IOptimisedSqlGenerator? generator;
    private readonly IQueryComparisonService? comparisonService;
    private IReadOnlyDictionary<string, double>? estimates;
    private CancellationTokenSource? operation;
    public AccessTabViewModel Filters { get; } = new();
    public FilterCostsViewModel FilterCosts { get; } = new();
    private DependencyAnalysis? profileAnalysis;
    public CardinalityViewModel Cardinality { get; } = new();
    public AsyncCommand ProfileCommand { get; }
    public SensitivityViewModel Sensitivity { get; } = new();
    public AsyncCommand SensitivityCommand { get; }
    private ExpandedQuery? relationshipQuery;
    public RelationshipsViewModel Relationships { get; } = new();
    public AsyncCommand ValidateRelationshipsCommand { get; }
    public QueryBlocksViewModel QueryBlocks { get; } = new();
    public RecommendationsViewModel? Recommendations { get; }
    public AccessTabViewModel Joins { get; } = new();
    private ColumnRow[] allRows = [];

    public MainViewModel(IQueryFileReader files, IDatabaseBrowser browser, IDependencyService service,
        IOptimisedSqlGenerator? generator = null, IQueryComparisonService? comparisonService = null,
        RecommendationsViewModel? recommendations = null)
    {
        Recommendations = recommendations;
        this.comparisonService = comparisonService;
        this.generator = generator;
        this.files = files;
        this.browser = browser;
        this.service = service;
        ConnectCommand = new(() => RunAsync(ConnectAsync), () => IsIdle && !string.IsNullOrWhiteSpace(Server));
        AnalyseCommand = new(() => RunAsync(AnalyseAsync), () => IsIdle && Database != null &&
            Databases.Contains(Database) && !string.IsNullOrWhiteSpace(Query));
        CancelCommand = new(() => { Cancel(); return Task.CompletedTask; }, () => !IsIdle);
        CompareCommand = new(() => RunAsync(CompareAsync), () => IsIdle && comparisonService != null &&
            Database != null && estimates != null && !string.IsNullOrWhiteSpace(OptimisedSql.Sql));
        CompareMaterialisedCommand = new(() => RunAsync(CompareMaterialisedAsync), () => IsIdle &&
            comparisonService is IMaterialisationComparison && Database != null && QueryBlocks.Materialisation != null);
        CompareStrategyCommand = new(() => RunAsync(CompareStrategyAsync), () => IsIdle && Database != null &&
            comparisonService != null && QueryBlocks.Strategy is { Available: true } strategy &&
            (strategy.Plan == null || comparisonService is IMaterialisationComparison));
        SensitivityCommand = new(() => RunAsync(CompareValuesAsync), () => IsIdle && service is IParameterSensitivity &&
            profileAnalysis != null && Sensitivity.Target != null);
        Sensitivity.PropertyChanged += (_, _) => SensitivityCommand.Refresh();
        ProfileCommand = new(() => RunAsync(ProfileAsync), () => IsIdle && Database != null &&
            browser is ICardinalitySource && profileAnalysis != null && Cardinality.CanRun);
        Cardinality.PropertyChanged += (_, _) => ProfileCommand.Refresh();
        ValidateRelationshipsCommand = new(() => RunAsync(ValidateRelationshipsAsync),
            () => IsIdle && Database != null && browser is IRelationshipValidator &&
                relationshipQuery != null && Relationships.Report.Findings.Count > 0);
        CalibrateCpuCommand = new(() => RunAsync(CalibrateCpuAsync),
            () => IsIdle && browser is ICpuCalibration && Database != null);
        CompareCombinationCommand = new(() => RunAsync(CompareCombinationAsync),
            () => IsIdle && Database != null && comparisonService != null && Combination != null &&
                (Combination.Estimate.Plan == null || comparisonService is IMaterialisationComparison));
        QueryBlocks.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(QueryBlocks.Strategy)) CompareStrategyCommand.Refresh();
        };
    }

    public AsyncCommand ConnectCommand { get; }
    public AsyncCommand AnalyseCommand { get; }
    public AsyncCommand CancelCommand { get; }
    public AsyncCommand CompareCommand { get; }
    public AsyncCommand CompareMaterialisedCommand { get; }
    public AsyncCommand CompareStrategyCommand { get; }
    public AsyncCommand CalibrateCpuCommand { get; }
    public AsyncCommand CompareCombinationCommand { get; }
    public CpuProfile Cpu
    {
        get;
        private set { field = value; Changed(); }
    } = CpuProfile.Default;
    public CombinationSearch SearchResults
    {
        get;
        private set { field = value; Changed(); Combination = value.Best; }
    } = CombinationSearch.Empty;
    public CombinedPlan? Combination
    {
        get;
        set { field = value; Changed(); CompareCombinationCommand.Refresh(); }
    }
    public string ComparedPlan
    {
        get;
        private set { field = value; Changed(); }
    } = "";
    public ComparisonResults? Comparison
    {
        get;
        private set { field = value; Changed(); }
    }
    public bool IsIdle => operation == null;
    public bool IsBusy => !IsIdle;
    public event PropertyChangedEventHandler? PropertyChanged;

    public string Server
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            Changed();
            if (TrustServerCertificate) TrustServerCertificate = false;
            else ResetConnection();
        }
    } = @"(localdb)\MSSQLLocalDB";

    public bool TrustServerCertificate
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            Changed();
            ResetConnection();
        }
    }

    public bool SampleIndexSizes
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            Changed();
            if (!value) RecommendationCompression = IndexCompression.None;
            Reset("Analyse again to update the index sizing estimates.");
        }
    } = true;

    public IReadOnlyList<IndexCompression> CompressionModes { get; } =
        [IndexCompression.None, IndexCompression.Row, IndexCompression.Page];

    public IndexCompression RecommendationCompression
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            Changed();
            Reset("Analyse again to update the compression estimates.");
        }
    }

    public ServerConnection Connection => new(Server.Trim(), TrustServerCertificate)
    {
        SampleIndexSizes = SampleIndexSizes,
        RecommendationCompression = SampleIndexSizes ? RecommendationCompression : IndexCompression.None
    };

    public bool CanBenchmark => IsIdle && Databases.Count > 0;

    private void ResetConnection()
    {
        Cpu = CpuProfile.Default;
        Databases = [];
        Database = null;
        Reset("Connect to load databases.");
    }

    public IReadOnlyList<string> Databases
    {
        get;
        private set { field = value; Changed(); }
    } = [];

    public string? Database
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            Changed();
            Reset(value == null ? "Choose a database." : "Ready to analyse.");
        }
    }

    public string Query
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            Changed();
            Reset(Database == null ? "Connect and select a database." : "Ready to analyse.");
        }
    } = "";

    public string Status
    {
        get;
        private set { field = value; Changed(); }
    } = "Connect to load databases.";

    public string Diagnostics
    {
        get;
        private set { field = value; Changed(); }
    } = "";

    public string Search
    {
        get;
        set { if (field == value) return; field = value; Changed(); FilterRows(); }
    } = "";

    public SqlPreview OptimisedSql
    {
        get;
        private set { field = value; Changed(); }
    } = new("", "Analyse a query to generate SQL.");

    public string ExpandedSql
    {
        get;
        private set { if (field == value) return; field = value; Changed(); }
    } = "";

    public IReadOnlyList<ColumnRow> Columns { get; private set; } = [];
    public ColumnRow? SelectedColumn
    {
        get;
        set
        {
            if (ReferenceEquals(field, value)) return;
            field = value;
            Changed();
            Changed(nameof(Indexes));
            Changed(nameof(IndexTitle));
        }
    }

    public IReadOnlyList<IndexRow> Indexes => SelectedColumn?.Indexes ?? [];
    public string IndexTitle => SelectedColumn == null ? "Select a column above" :
        $"{SelectedColumn.Label}   ·   {Indexes.Count} indexes";

    public async Task LoadAsync(string path, CancellationToken cancellationToken = default) =>
        Query = await files.ReadAsync(path, cancellationToken);

    public void Cancel() => operation?.Cancel();

    private async Task ConnectAsync(CancellationToken token)
    {
        Database = null;
        Databases = [];
        Reset("Connecting…");
        var names = await browser.ListAsync(Connection, token);
        token.ThrowIfCancellationRequested();
        Databases = names;
        Database = names.FirstOrDefault();
        Status = names.Count == 0 ? "No accessible databases." : $"Connected · {names.Count} databases available";
    }

    public string ParameterText
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            Changed();
            Reset("Parameter values changed. Analyse again.");
        }
    } = "";

    private ServerConnection QueryConnection => Connection with { Parameters = QueryParameters.Parse(ParameterText), Cpu = Cpu };

    private async Task CompareValuesAsync(CancellationToken token)
    {
        var snapshot = profileAnalysis!;
        var target = Sensitivity.Target!;
        var values = Sensitivity.ExtraValues;
        Status = $"Comparing plans for {target.Name}…";
        var report = await ((IParameterSensitivity)service).CompareValuesAsync(snapshot, target, values, token);
        token.ThrowIfCancellationRequested();
        if (!ReferenceEquals(snapshot, profileAnalysis) || target != Sensitivity.Target || values != Sensitivity.ExtraValues) return;
        Sensitivity.Load(report);
        Status = "Parameter comparison complete. No SQL executed.";
    }

    private async Task ProfileAsync(CancellationToken token)
    {
        var snapshot = profileAnalysis!;
        var profiler = ((ICardinalitySource)browser).GetProfiler(QueryConnection, Database!);
        Status = "Verifying table sizes and counting rows…";
        var result = await profiler.ProfileAsync(snapshot, Cardinality.Policy!, token);
        token.ThrowIfCancellationRequested();
        if (!ReferenceEquals(snapshot, profileAnalysis)) return;
        Cardinality.Load(result);
        Status = result.Diagnostics.Count == 0 ? "Actual row counts complete." : "Counts skipped. See Cardinality.";
    }

    private async Task ValidateRelationshipsAsync(CancellationToken token)
    {
        var query = relationshipQuery!;
        Status = "Checking orphan rows and duplicate keys…";
        var report = await ((IRelationshipValidator)browser).ValidateAsync(Connection, Database!, query, token);
        token.ThrowIfCancellationRequested();
        if (!ReferenceEquals(relationshipQuery, query)) return;
        Relationships.Load(report);
        Status = "Relationship checks complete. No constraints changed.";
    }

    private async Task AnalyseAsync(CancellationToken token)
    {
        Reset("Analysing SQL and reading metadata…");
        var report = await service.AnalyseAsync(QueryConnection, Database!, Query, token);
        token.ThrowIfCancellationRequested();
        Diagnostics = string.Join(Environment.NewLine, report.Diagnostics.Select(d => $"{d.Severity}: {d.Message}"));
        Filters.Load(report, joins: false);
        FilterCosts.Load(report);
        profileAnalysis = report.Analysis;
        Cardinality.Load(report.Cardinality);
        Sensitivity.Reset(report);
        relationshipQuery = report.Analysis?.Query;
        Relationships.Load(report.Relationships);
        QueryBlocks.Load(report.Analysis?.Query.Blocks, report.Analysis?.Query.ViewJoins);
        SearchResults = report.Analysis?.Query.Blocks.Search ?? CombinationSearch.Empty;
        Recommendations?.Load(report);
        Joins.Load(report, joins: true);
        allRows = AnalysisRows.Create(report).ToArray();
        ExpandedSql = report.Analysis?.Query.ExpandedSql ?? "";
        if (report.Analysis != null && generator != null)
        {
            OptimisedSql = generator.Generate(report.Analysis.Query, FilterCosts.Plan);
            if (OptimisedSql.Sql.Length > 0)
                estimates = ComparisonResults.Estimates(report.Analysis.Query, FilterCosts.Plan);
        }
        FilterRows();
        Status = report.Analysis is not { } result ? "Check the SQL syntax." :
            $"{result.Dependencies.Count} table references   ·   {result.Dependencies.Sum(d => d.Columns.Count)} required columns   ·   {report.Diagnostics.Count} diagnostics";
    }

    private async Task CalibrateCpuAsync(CancellationToken token)
    {
        var connection = Connection;
        Status = "Measuring CPU costs in tempdb…";
        var profile = await ((ICpuCalibration)browser).CalibrateAsync(connection, token);
        token.ThrowIfCancellationRequested();
        if (Connection.Name != connection.Name) return;
        Cpu = profile;
        Reset("CPU calibration complete. Analyse to apply the new weights.");
    }

    private async Task CompareCombinationAsync(CancellationToken token)
    {
        var selected = Combination!;
        var estimate = selected.Estimate;
        Comparison = null;
        Diagnostics = "";
        ComparedPlan = selected.Choices;
        Status = "Running original and combined plan…";
        var result = estimate.Plan is { } plan
            ? await ((IMaterialisationComparison)comparisonService!).CompareMaterialisedAsync(
                QueryConnection, Database!, Query, plan, token)
            : await comparisonService!.CompareAsync(QueryConnection, Database!, Query, estimate.Sql, token);
        token.ThrowIfCancellationRequested();
        if (!SearchResults.Plans.Any(p => ReferenceEquals(p, selected))) return;
        Comparison = new(result, new Dictionary<string, double>(), estimate.Reads);
        Status = "Combined plan comparison complete. See Comparison.";
    }

    private async Task CompareStrategyAsync(CancellationToken token)
    {
        var strategy = QueryBlocks.Strategy!;
        var block = QueryBlocks.Selected!;
        Comparison = null;
        Diagnostics = "";
        ComparedPlan = $"Original vs {strategy.Strategy} · block {block.Id} ({block.Name})";
        Status = "Comparing selected block strategy…";
        var result = strategy.Plan is { } plan
            ? await ((IMaterialisationComparison)comparisonService!).CompareMaterialisedAsync(
                QueryConnection, Database!, Query, plan, token)
            : await comparisonService!.CompareAsync(QueryConnection, Database!, Query, strategy.Sql, token);
        token.ThrowIfCancellationRequested();
        if (!QueryBlocks.Blocks.Any(b => ReferenceEquals(b, block))) return;
        Comparison = new(result, new Dictionary<string, double>(), strategy.Reads);
        Status = "Strategy comparison complete.";
    }

    private async Task CompareMaterialisedAsync(CancellationToken token)
    {
        var plan = QueryBlocks.Materialisation!;
        Comparison = null;
        Diagnostics = "";
        ComparedPlan = "Original vs materialised";
        Status = "Running original SQL and temporary-table plan…";
        var result = await ((IMaterialisationComparison)comparisonService!).CompareMaterialisedAsync(
            QueryConnection, Database!, Query, plan, token);
        token.ThrowIfCancellationRequested();
        if (plan != QueryBlocks.Materialisation) return;
        Comparison = new(result, new Dictionary<string, double>());
        Status = "Materialised comparison complete.";
    }

    private async Task CompareAsync(CancellationToken token)
    {
        Comparison = null;
        Diagnostics = "";
        ComparedPlan = "Original vs optimised";
        Status = "Running original and optimised SQL…";
        var snapshot = estimates!;
        var result = await comparisonService!.CompareAsync(QueryConnection, Database!, Query, OptimisedSql.Sql, token);
        token.ThrowIfCancellationRequested();
        if (snapshot != estimates) return;
        Comparison = new(result, snapshot);
        Status = "Comparison complete.";
    }

    private async Task RunAsync(Func<CancellationToken, Task> action)
    {
        using var source = new CancellationTokenSource();
        operation = source;
        Refresh();
        try { await action(source.Token); }
        catch (OperationCanceledException) { Status = "Cancelled."; }
        catch (Exception error) { Status = "Operation failed."; Diagnostics = error.Message; }
        finally { operation = null; Refresh(); }
    }

    private void Reset(string status)
    {
        estimates = null;
        ComparedPlan = "";
        Comparison = null;
        Status = status;
        Diagnostics = "";
        ExpandedSql = "";
        OptimisedSql = new("", "Analyse a query to generate SQL.");
        Filters.Load(null, joins: false);
        FilterCosts.Load(null);
        profileAnalysis = null;
        Cardinality.Load(CardinalityAnalysis.Empty);
        Sensitivity.Reset(null);
        relationshipQuery = null;
        Relationships.Load(RelationshipReport.Empty);
        QueryBlocks.Load(null);
        SearchResults = CombinationSearch.Empty;
        Recommendations?.Load(null);
        Joins.Load(null, joins: true);
        if (allRows.Length > 0)
        {
            allRows = [];
            FilterRows();
        }
        Refresh();
    }

    private void FilterRows()
    {
        bool Matches(string text) => text.Contains(Search.Trim(), StringComparison.OrdinalIgnoreCase);
        Columns = allRows.Where(r => Matches(r.Table) || Matches(r.Name) || Matches(r.Alias)).ToArray();
        Changed(nameof(Columns));
        SelectedColumn = Columns.FirstOrDefault();
    }

    private void Refresh()
    {
        Changed(nameof(CanBenchmark));
        Changed(nameof(IsIdle));
        Changed(nameof(IsBusy));
        ConnectCommand.Refresh();
        AnalyseCommand.Refresh();
        CompareCommand.Refresh();
        CompareMaterialisedCommand.Refresh();
        CompareStrategyCommand.Refresh();
        SensitivityCommand.Refresh();
        ProfileCommand.Refresh();
        ValidateRelationshipsCommand.Refresh();
        CalibrateCpuCommand.Refresh();
        CompareCombinationCommand.Refresh();
        CancelCommand.Refresh();
    }

    private void Changed([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new(name));
}
