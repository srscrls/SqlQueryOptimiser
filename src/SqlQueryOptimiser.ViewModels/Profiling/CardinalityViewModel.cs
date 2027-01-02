using System.ComponentModel;
using SqlQueryOptimiser.Core.Analysis;

namespace SqlQueryOptimiser.ViewModels;

public sealed class CardinalityViewModel : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    private CardinalityAnalysis report = CardinalityAnalysis.Empty;
    public string Limit
    {
        get;
        set { field = value; PropertyChanged?.Invoke(this, new(nameof(Limit))); PropertyChanged?.Invoke(this, new(nameof(Summary))); }
    } = "100000";

    public bool ShowTables
    {
        get;
        set { field = value; Update(); }
    }

    public ProfilingPolicy? Policy => long.TryParse(Limit, out var limit) && limit > 0
        ? ProfilingPolicy.AllowLiveCounts(limit) : null;
    public bool CanRun => Policy != null && report.Stages.Count > 0;
    public IReadOnlyList<CardinalityStage> Rows { get; private set; } = [];
    public CardinalityStage? Selected
    {
        get;
        set { field = value; PropertyChanged?.Invoke(this, new(nameof(Selected))); }
    }
    public string Summary
    {
        get
        {
            if (Policy == null) return "Enter a positive whole number for the per-table limit.";
            if (report.Diagnostics.Count > 0) return string.Join(" ", report.Diagnostics.Select(d => d.Message));
            if (Rows.Count == 0) return "Analyse a query to inspect its estimated rows.";
            var observed = Rows.Count(s => s.Actual != null);
            if (observed == 0) return "Estimates only. Choose Run counts to verify table sizes and measure the selected plan.";
            var largest = Rows.Where(s => s.RelativeError != null).MaxBy(s => Math.Abs(s.RelativeError!.Value));
            return $"{observed} measured stages" + (largest == null ? "" : $" · Largest relative difference: {largest.Scope} / {largest.Operation} · {largest.Label} · {largest.RelativeError:+0.0%;-0.0%;0%}");
        }
    }

    public void Load(CardinalityAnalysis result)
    {
        report = result;
        Update();
    }

    private void Update()
    {
        Rows = ShowTables || report.Stages.All(s => s.Operation == "Table") ? report.Stages :
            report.Stages.Where(s => s.Operation != "Table").ToArray();
        Selected = Rows.FirstOrDefault(s => s.CountSql == Selected?.CountSql) ?? Rows.FirstOrDefault();
        PropertyChanged?.Invoke(this, new(null));
    }
}
