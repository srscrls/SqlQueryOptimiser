using System.ComponentModel;
using SqlQueryOptimiser.Core;
using SqlQueryOptimiser.Core.Analysis;

namespace SqlQueryOptimiser.ViewModels;

public sealed class RecommendationsViewModel(IIndexRecommender recommender, IIndexScenarioOptimiser optimiser,
    IIndexScriptGenerator scripts) : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    private DependencyAnalysis? analysis;
    public IReadOnlyList<RecommendationRow> Rows { get; private set; } = [];
    public RecommendationRow? Selected
    {
        get;
        set
        {
            field = value;
            PropertyChanged?.Invoke(this, new(nameof(Selected)));
        }
    }
    public IndexScenario? Baseline { get; private set; }
    public IndexScenario? Simulation { get; private set; }
    public IReadOnlyList<ScenarioStep> CurrentSteps => Steps(Baseline);
    public IReadOnlyList<ScenarioStep> ProposedSteps => Steps(Simulation);
    public string Summary { get; private set; } = "Analyse a query to simulate indexes.";
    public string SelectedSql => string.Join(Environment.NewLine + Environment.NewLine,
        Rows.Where(r => r.Included).Select(r => r.Script));

    private IReadOnlyList<ScenarioStep> Steps(IndexScenario? scenario)
    {
        if (scenario == null || analysis == null) return [];
        if (scenario.Plan.Steps.Count > 0)
            return scenario.Plan.Steps.Select(s => new ScenarioStep(s.Table, s.Algorithm + " · " + s.Access, s.Index, s.Pages)).ToArray();
        return scenario.Costs.Select(pair =>
        {
            var path = pair.Value.Paths.FirstOrDefault(p => p.Pages != null);
            return new ScenarioStep(analysis.Query.ResolvedObjects[pair.Key].Name.Name,
                path == null ? "Unknown" : new CostRow(path).Operation, path?.Index ?? "—", (double?)path?.Pages);
        }).ToArray();
    }

    public void Load(DependencyReport? report)
    {
        analysis = report?.Diagnostics.Any(d => d.Severity != DiagnosticSeverity.Information) == false ? report.Analysis : null;
        Baseline = analysis == null ? null : optimiser.Evaluate(analysis, []);
        Rows = analysis == null ? [] : (report?.Recommendations ?? recommender.Suggest(analysis))
            .Select(r => new RecommendationRow(r, scripts.Generate(r), Recalculate)).ToArray();
        Selected = Rows.FirstOrDefault();
        Recalculate();
    }

    private void Recalculate()
    {
        var selected = Rows.Where(r => r.Included).Select(r => r.Candidate).ToArray();
        Simulation = selected.Length == 0 || analysis == null ? Baseline : optimiser.Evaluate(analysis, selected);
        if (analysis != null && Baseline != null && Simulation != null)
            foreach (var row in Rows) row.Update(analysis, Baseline, Simulation);
        var savings = Baseline?.Pages - Simulation?.Pages;
        var storage = selected.Sum(r => r.Size.Bytes) / 1048576;
        var comparison = savings == null ? "Total unavailable. Showing individual access costs where possible." :
            $"Estimated pages   {Baseline!.Pages:N2} → {Simulation!.Pages:N2}     •     Saving   {savings:N2}" +
            (Baseline.Pages > 0 ? $" ({savings / Baseline.Pages:P1})" : "");
        Summary = analysis == null ? "A complete analysis is required." :
            (Rows.Count == 0 ? "No new candidates.   " : "") + comparison + $"     •     Selected   {selected.Length}     •     Storage   {storage:N3} MiB";
        if (Baseline?.Plan.Ordering.FirstOrDefault() is { } before && Simulation?.Plan.Ordering.FirstOrDefault() is { } after)
            Summary += $"   •   Aggregate {before.Aggregation} → {after.Aggregation}   •   Sort {before.Sort} → {after.Sort}";
        PropertyChanged?.Invoke(this, new(null));
    }
}
