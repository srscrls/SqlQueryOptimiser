using System.ComponentModel;
using SqlQueryOptimiser.Core.Analysis;

namespace SqlQueryOptimiser.ViewModels;

public sealed class RelationshipsViewModel : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    public RelationshipReport Report { get; private set; } = RelationshipReport.Empty;
    public RelationshipFinding? Selected
    {
        get;
        set { field = value; PropertyChanged?.Invoke(this, new(nameof(Selected))); }
    }

    public string Summary => Report.Findings.Count == 0 ? "No supported relationships found." :
        $"{Report.Findings.Count} relationships  ·  " +
        (Report.Checked ? $"{Report.Findings.Count(f => f.Violations > 0)} failed checks" : "Data unchecked") +
        $"  ·  {Report.Impact.Count} potentially removable view inputs  ·  {Report.ScanPages?.ToString("N0") ?? "Unknown"} full-scan pages";

    public void Load(RelationshipReport report)
    {
        var previous = Selected;
        Report = report;
        PropertyChanged?.Invoke(this, new(nameof(Report)));
        PropertyChanged?.Invoke(this, new(nameof(Summary)));
        Selected = report.Findings.FirstOrDefault(f => f.Scope == previous?.Scope && f.Relationship == previous.Relationship)
            ?? report.Findings.FirstOrDefault();
    }
}
