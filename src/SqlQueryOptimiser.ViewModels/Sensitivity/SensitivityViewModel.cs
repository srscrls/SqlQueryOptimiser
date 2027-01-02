using System.ComponentModel;
using SqlQueryOptimiser.Core;
using SqlQueryOptimiser.Core.Analysis;

namespace SqlQueryOptimiser.ViewModels;

public sealed class SensitivityViewModel : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    public IReadOnlyList<ParameterTarget> Targets { get; private set; } = [];
    public SensitivityReport Report { get; private set; } = SensitivityReport.Empty;
    public ParameterTarget? Target
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            ExtraValues = "";
            Load(SensitivityReport.Empty);
        }
    }
    public string ExtraValues
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            Load(SensitivityReport.Empty);
        }
    } = "";
    public bool ChangesOnly
    {
        get;
        set { field = value; Update(); }
    }
    public SensitivityCase? Selected
    {
        get;
        set { field = value; PropertyChanged?.Invoke(this, new(nameof(Selected))); }
    }
    public IReadOnlyList<SensitivityCase> Rows { get; private set; } = [];
    public string Summary => Targets.Count == 0
        ? "Analyse a query with a direct parameter comparison, for example WHERE CompanyRef = @company. Enter the current value under Parameters."
        : Report.Summary;

    public void Reset(DependencyReport? report)
    {
        Targets = report?.Analysis is { } analysis && report.Diagnostics.All(d => d.Severity == DiagnosticSeverity.Information)
            ? ParameterTarget.Find(analysis) : [];
        Target = Targets.FirstOrDefault();
        ExtraValues = "";
        Load(SensitivityReport.Empty);
    }

    public void Load(SensitivityReport report)
    {
        Report = report;
        Update();
    }

    private void Update()
    {
        Rows = ChangesOnly ? Report.Cases.Where(c => c.Changed || c == Report.Baseline).ToArray() : Report.Cases;
        Selected = Rows.FirstOrDefault(c => c.Changed) ?? Rows.FirstOrDefault();
        PropertyChanged?.Invoke(this, new(null));
    }
}
