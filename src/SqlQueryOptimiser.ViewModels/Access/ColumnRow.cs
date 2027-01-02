using SqlQueryOptimiser.Core;
using SqlQueryOptimiser.Core.Analysis;

namespace SqlQueryOptimiser.ViewModels;

public sealed record ColumnRow(string Table, string Alias, int Reference, string Name, string DataType,
    IReadOnlySet<ColumnUse> Uses, bool Indexed, IReadOnlyList<IndexRow> Indexes)
{
    public bool Project => Uses.Contains(ColumnUse.Projection);
    public bool Filter => Uses.Contains(ColumnUse.Filter);
    public bool Join => Uses.Contains(ColumnUse.Join);
    public bool Group => Uses.Contains(ColumnUse.Grouping);
    public bool Order => Uses.Contains(ColumnUse.Ordering);
    public bool Argument => Uses.Contains(ColumnUse.FunctionArgument);
    public string Seek => !Filter && !Join ? "N/A"
        : Indexes.Any(i => i.Seek == "Yes") ? "Yes"
        : Indexes.Any(i => i.Seek == "Conditional") ? "Conditional"
        : Indexes.Any(i => i.Seek == "Unknown") ? "Unknown" : "No";
    public string Label => $"{Table} {Alias}  ·  #{Reference}  ·  {Name}";
}
