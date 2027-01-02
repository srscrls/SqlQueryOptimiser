using System.ComponentModel;
using SqlQueryOptimiser.Core;
using SqlQueryOptimiser.Core.Analysis;

namespace SqlQueryOptimiser.ViewModels;

public sealed class RecommendationRow(IndexRecommendation candidate, string script, Action changed) : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    public IndexRecommendation Candidate => candidate;
    public string Script => script;
    public string Table => string.Join(".", new[] { candidate.Table.Schema, candidate.Table.Name }.OfType<string>());
    public string Keys => string.Join(", ", candidate.Index.OrderedKeys.Select(k => k.Column + (k.Descending ? " DESC" : "")));
    public string Includes => string.Join(", ", candidate.Index.IncludedColumns);
    public string Overlap => candidate.Overlaps.Count == 0 ? "None" : string.Join(", ", candidate.Overlaps);
    public double? ExistingPages { get; private set; }
    public double? ProposedPages { get; private set; }
    public double? TableSaving => ExistingPages - ProposedPages;
    public bool Used { get; private set; }

    internal void Update(DependencyAnalysis analysis, IndexScenario baseline, IndexScenario simulation)
    {
        var references = analysis.Query.UnderlyingTables.Where(t =>
            analysis.Query.ResolvedObjects[t.Id].Name == candidate.Table).Select(t => t.Id).ToHashSet();
        double? TablePages(IndexScenario scenario) => scenario.Plan.Steps.Count > 0
            ? scenario.Plan.Steps.Where(s => references.Contains(s.Reference)).Sum(s => s.Pages)
            : scenario.Pages;
        ExistingPages = TablePages(baseline);
        ProposedPages = TablePages(simulation);
        bool Matches(string name, IReadOnlyList<IndexCost> branches) =>
            name == candidate.Index.Name || branches.Any(b => b.Index == candidate.Index.Name);
        Used = Included && (simulation.Plan.Steps.Count > 0
            ? simulation.Plan.Steps.Any(s => references.Contains(s.Reference) && Matches(s.Index, s.Branches))
            : simulation.Pages != null && simulation.Costs.Values.Single().Paths
                .FirstOrDefault(p => p.Pages != null) is { } path && Matches(path.Index, path.Branches));
        foreach (var property in new[] { nameof(ExistingPages), nameof(ProposedPages), nameof(TableSaving), nameof(Used) })
            PropertyChanged?.Invoke(this, new(property));
    }

    public decimal SizeMiB => candidate.Size.Bytes / 1048576;
    public bool Included
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            PropertyChanged?.Invoke(this, new(nameof(Included)));
            changed();
        }
    } = candidate.Index.FilterPredicate == null && !candidate.Purpose.EndsWith("narrow", StringComparison.Ordinal);
    public string Calculation
    {
        get
        {
            var s = candidate.Size;
            return $"""
                {candidate.Index.Name}
                {(candidate.Index.FilterPredicate == null ? "All rows" : "WHERE " + candidate.Index.FilterPredicate + (candidate.Index.FilterRowsUnknown ? " · unknown selectivity, sized at full table" : ""))}
                Compression   {candidate.Index.Compression.ToString().ToUpperInvariant()}   {(s.Sample != null ? $"Measured on {s.Sample.Rows:N0} temporary rows" : candidate.Index.Compression != IndexCompression.None ? "Sample unavailable. Using uncompressed estimates." : "")}
                Implicit locator   {(s.ImplicitColumns.Count == 0 ? "Already in index" : string.Join(", ", s.ImplicitColumns))}
                Leaf   8,096 × {s.LeafUtilisation:P2} / ({s.EffectiveLeafBytes:N2} bytes + 2 slot) → {s.RowsPerPage:N0} rows/page
                {s.Rows:N0} rows / {s.RowsPerPage:N0} rounded up → {s.Leaves:N0} leaf pages
                Branch   8,096 / ({s.EffectiveBranchBytes:N2} bytes + 2 slot) → {s.Fanout:N0} children/page{(s.Sample is { BranchBytes: null } ? " (uncompressed fallback)" : "")}
                {s.BranchPages:N0} upper pages   •   Depth {s.Depth}   •   {s.Bytes:N0} bytes
                {(s.Leaves <= 1 ? "Single leaf or empty index" : s.PeerCount == 0 ? "Packed fallback. No eligible peers." : $"Median utilisation of {s.PeerCount} other indexes.")}
                {(s.VariableWidth ? string.Join(", ", s.WidthDetails) : "Fixed-width columns.")}
                Shared leading key   {Overlap}
                """;
        }
    }
}
