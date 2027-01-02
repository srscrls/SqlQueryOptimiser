namespace SqlQueryOptimiser.Core.Analysis;

public sealed record QueryBlock(int Id, int? ParentId, BlockKind Kind, string Name, string Sql,
    IReadOnlyList<BlockInput> Inputs, IReadOnlyList<BlockColumn> Columns, IReadOnlyList<string> UniqueKey,
    IReadOnlyList<string> OuterColumns, int References, long? InputRows, long? FilteredRows, long? OutputRows,
    string Explanation)
{
    public int StartOffset { get; init; }
    public IReadOnlyList<StrategyEstimate> Strategies { get; init; } = [];
    public string BestStrategy => string.Join(" / ", Strategies.Where(s => s.Rank == 1).Select(s => s.Strategy));
    public bool Correlated => OuterColumns.Count > 0;
    public int? RowBytes => BlockEstimates.Width(Columns);
    public long? Pages => BlockEstimates.Pages(OutputRows, RowBytes);
}
