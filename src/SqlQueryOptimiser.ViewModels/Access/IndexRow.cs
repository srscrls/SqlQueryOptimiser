using SqlQueryOptimiser.Core;
using SqlQueryOptimiser.Core.Analysis;

namespace SqlQueryOptimiser.ViewModels;

public sealed record IndexRow(string Name, string Type, string Keys, string Included,
    string Covering, string Missing, string Status, string Seek, string SeekReason,
    long? ApproximateRows, long? UsedBytes, bool IsUnique = false, long? LeafPages = null,
    int? IntermediateLevels = null, int? Depth = null)
{
    internal int Rank => (Assessment?.Potential, Covering) switch
    {
        (SeekPotential.Yes or SeekPotential.Conditional, "Yes") => 0,
        (SeekPotential.Yes or SeekPotential.Conditional, "No") => 1,
        (SeekPotential.No, "Yes") => 2,
        (SeekPotential.No, "No") => 3,
        _ => 4
    };

    public string State { get; init; } = "—";
    public IReadOnlyList<IndexRow> Branches { get; init; } = [];
    public bool IsGroup => Branches.Count > 0;
    public bool IsBranch { get; init; }
    public string DisplayIndex => IsGroup ? $"{Branches.Count} indexes" : IsBranch ? $"    ↳  {Name}" : Name;
    public string DisplayState => Status is "Disabled" or "Filtered" ? Status : State;
    public StatisticsContext? Statistics { get; init; }
    public string? FilterPredicate { get; init; }
    public string? FilterDisplay => FilterPredicate == null ? null : $"{Status} · {FilterPredicate}";
    public double? EstimatedPages { get; init; }
    public double? ProbeRows { get; init; }
    public Func<TippingPointViewModel>? OpenEstimate { get; init; }
    public bool CanEstimate => OpenEstimate != null;
    internal SeekAssessment? Assessment { get; init; }

    internal IndexRow ForColumn(RequiredColumn column)
    {
        if (!column.Uses.Contains(ColumnUse.Filter) && !column.Uses.Contains(ColumnUse.Join))
            return this with { Seek = "N/A", SeekReason = "No filter or join on this column." };

        var potential = Assessment?.ForColumn(column.Name) ?? SeekPotential.Unknown;
        var reason = potential == SeekPotential.No && Assessment?.Potential is SeekPotential.Yes or SeekPotential.Conditional
            ? $"{column.Name} is outside the seek prefix. {SeekReason}" : SeekReason;
        return this with { Seek = potential.ToString(), SeekReason = reason };
    }

    public long? ExpectedRows => Seek == "Yes" ? Assessment?.EstimatedRows : null;
    public long? RowsRead => Seek == "Yes" ? ExpectedRows ?? ApproximateRows : null;
    public string? RowsReadDisplay => RowsRead is long rows
        ? ExpectedRows == null ? $"{rows:N0} (fallback)" : $"{rows:N0}"
        : null;
    public string? EstimateSource => Seek != "Yes" ? null
        : ApproximateRows == 0 ? "Empty index according to approximate counts."
        : ExpectedRows == null ? "No point estimate. Rows read uses the approximate full index count."
        : Assessment?.UniquePoint == true ? "Full unique key equality. At most one matching row."
        : Assessment?.EstimateDetail;

    public string Size => UsedBytes switch
    {
        null => "—",
        0 => "0 B",
        < (1L << 20) => $"{UsedBytes / 1024d:N0} KiB",
        < (1L << 30) => $"{UsedBytes / (double)(1L << 20):N2} MiB",
        < (1L << 40) => $"{UsedBytes / (double)(1L << 30):N2} GiB",
        _ => $"{UsedBytes / (double)(1L << 40):N2} TiB"
    };
}
