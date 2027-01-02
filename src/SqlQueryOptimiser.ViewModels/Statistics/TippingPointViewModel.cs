using System.ComponentModel;
using System.Globalization;
using SqlQueryOptimiser.Core.Analysis;

namespace SqlQueryOptimiser.ViewModels;

public sealed class TippingPointViewModel : INotifyPropertyChanged
{
    private readonly LookupCost? cost;
    private string input;

    public TippingPointViewModel(IndexMetadata index, IndexMetadata clustered, IReadOnlyList<double>? points = null)
    {
        Indexes = $"{index.Name}   →   {clustered.Name}";
        cost = LookupCost.Create(index, clustered, points);
        var first = cost?.FirstCheaperScan();
        input = (first ?? cost?.Rows)?.ToString() ?? "";
        Summary = cost == null ? "Estimate unavailable"
            : first is long n ? $"Scan costs fewer pages from {n:N0} rows ({(decimal)n / cost.Rows:P4})"
            : "Scan never costs fewer pages within this row count";
        Details = cost == null
            ? "Requires a positive nonclustered row count, leaf page counts and tree depths for both indexes. Check the catalog statistics and permissions."
            : $"Nonclustered index   ·   {cost.Rows:N0} rows on {cost.IndexLeaves:N0} leaf pages\n" +
              $"Clustered scan   ·   {cost.ScanPages:N0} leaf pages\n" +
              $"Probes   ·   {cost.Probes:N0}   ·   {cost.Descent} upper pages + range pages + {cost.LookupDepth} pages per lookup";
        Boundary = first is > 1 ? Compare(first.Value - 1) + "\n" + Compare(first.Value)
            : cost == null ? "" : Compare(first ?? cost.Rows);
    }

    public string Indexes { get; }
    public string Summary { get; }
    public string Details { get; }
    public string Boundary { get; }
    public bool Available => cost != null;
    public event PropertyChangedEventHandler? PropertyChanged;

    public string Input
    {
        get => input;
        set
        {
            input = value;
            PropertyChanged?.Invoke(this, new(nameof(Input)));
            PropertyChanged?.Invoke(this, new(nameof(Result)));
        }
    }

    public string Result => cost == null ? "" :
        long.TryParse(input, NumberStyles.Integer | NumberStyles.AllowThousands, CultureInfo.CurrentCulture, out var rows)
        && rows >= 1 && rows <= cost.Rows
            ? $"{cost.Descent} + {cost.RangePages(rows):N0} + {rows:N0} × {cost.LookupDepth}\n{Compare(rows)}"
            : $"Enter a whole number from 1 to {cost.Rows:N0}.";

    private string Compare(long rows)
    {
        var pages = cost!.SeekPages(rows);
        var verdict = pages == cost.ScanPages ? "Tie" : pages < cost.ScanPages ? "Seek wins" : "Scan wins";
        return $"{rows:N0} rows   ·   seek {pages:N0} vs scan {cost.ScanPages:N0} pages   ·   {verdict}";
    }
}
