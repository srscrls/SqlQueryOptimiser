using System.ComponentModel;
using SqlQueryOptimiser.Core.Analysis;

namespace SqlQueryOptimiser.ViewModels;

public sealed class QueryBlocksViewModel : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    private QueryBlock? selected;
    public IReadOnlyList<ViewJoinDecision> ViewJoins { get; private set; } = [];
    public IReadOnlyList<QueryBlock> Blocks { get; private set; } = [];
    public string Summary { get; private set; } = "Analyse a SELECT to see query blocks.";
    public IMaterialisationPlan? Materialisation { get; private set; }
    public string MaterialisationMessage { get; private set; } = "Analyse a SELECT to see staging options.";
    public string Preview { get; private set; } = "";
    public StrategyEstimate? Strategy
    {
        get;
        set
        {
            if (ReferenceEquals(field, value)) return;
            field = value;
            PropertyChanged?.Invoke(this, new(nameof(Strategy)));
        }
    }

    public QueryBlock? Selected
    {
        get => selected;
        set
        {
            if (ReferenceEquals(selected, value)) return;
            selected = value;
            PropertyChanged?.Invoke(this, new(nameof(Selected)));
            PropertyChanged?.Invoke(this, new(nameof(Details)));
            Strategy = value?.Strategies.FirstOrDefault(s => s.Available);
        }
    }

    public string Details => Selected is { } block
        ? $"{block.Explanation}  Unique key: {List(block.UniqueKey)}.  Outer references: {List(block.OuterColumns)}."
        : "";

    private static string List(IReadOnlyList<string> items) => items.Count == 0 ? "none identified" : string.Join(", ", items);

    public void Load(BlockReport? report, IReadOnlyList<ViewJoinDecision>? viewJoins = null)
    {
        ViewJoins = viewJoins ?? [];
        PropertyChanged?.Invoke(this, new(nameof(ViewJoins)));
        Blocks = report?.Blocks ?? [];
        Preview = report?.RewrittenSql ?? "";
        Materialisation = report?.Materialisation;
        MaterialisationMessage = report?.MaterialisationMessage ?? "Analyse a SELECT to see staging options.";
        PropertyChanged?.Invoke(this, new(nameof(Materialisation)));
        PropertyChanged?.Invoke(this, new(nameof(MaterialisationMessage)));
        Summary = report switch
        {
            null => "Analyse a SELECT to see query blocks.",
            { Blocks.Count: 0 } => "Block analysis requires one SELECT statement.",
            { Transformations.Count: > 0 } => string.Join(" ", report.Transformations),
            { HasBoundaries: true } => "Separate scopes retained. No safe rewrite matched.",
            _ => "Single query block."
        };
        PropertyChanged?.Invoke(this, new(nameof(Blocks)));
        PropertyChanged?.Invoke(this, new(nameof(Summary)));
        PropertyChanged?.Invoke(this, new(nameof(Preview)));
        Selected = Blocks.FirstOrDefault();
    }
}
