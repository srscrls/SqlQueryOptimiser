namespace SqlQueryOptimiser.Core.Analysis;

public enum BlockKind { Main, Cte, Derived, Scalar, Exists, In, Apply, Branch }

public sealed record BlockColumn(string Name, string Type, int? Bytes, bool? Nullable,
    IReadOnlyList<string> Origins, double? DistinctValues = null)
{
    public int? MaxBytes { get; init; }
    public string Lineage => string.Join(", ", Origins);
}

public sealed record BlockInput(string Alias, string Source, int? BlockId, long? Rows)
{
    public ReferenceId? Reference { get; init; }
}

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

public sealed record BlockReport(IReadOnlyList<QueryBlock> Blocks, string? RewrittenSql,
    IReadOnlyList<string> Transformations, bool HasBoundaries)
{
    public JoinPlan? AggregatePlan { get; init; }
    public CombinationSearch Search { get; init; } = CombinationSearch.Empty;
    public IMaterialisationPlan? Materialisation { get; init; }
    public string MaterialisationMessage { get; init; } = "No intermediate query block to materialise.";
    public static BlockReport Empty { get; } = new([], null, [], false);
}

public interface IQueryBlockAnalyser
{
    ExpandedQuery Analyse(ExpandedQuery query);
}

public static class BlockEstimates
{
    public static int? Width(IReadOnlyList<BlockColumn> columns)
    {
        if (columns.Count == 0 || columns.Any(c => c.Bytes == null)) return null;
        var variable = columns.Count(c => c.Type.ToLowerInvariant().Split('(')[0] is
            "varchar" or "nvarchar" or "varbinary" or "sql_variant");
        var width = 6 + (columns.Count + 7) / 8 + columns.Sum(c => (long)c.Bytes!.Value) +
            (variable > 0 ? 2 + 2 * variable : 0);
        return width <= int.MaxValue ? (int)width : null;
    }

    public static long? Pages(long? rows, int? bytes)
    {
        if (rows == 0) return 0;
        if (rows is not > 0 || bytes is not (> 0 and <= 8060)) return null;
        var capacity = 8096 / (bytes.Value + 2);
        return 1 + (rows.Value - 1) / capacity;
    }

    public static long? Groups(long? rows, IEnumerable<double?> distinct)
    {
        if (rows == 0) return 0;
        if (rows == null) return null;
        double groups = 1;
        foreach (var count in distinct)
        {
            if (count is not > 0) return null;
            groups *= count.Value;
            if (groups >= rows) return rows;
        }
        return Ceiling(groups);
    }

    public static long? Ceiling(double? value) => value is >= 0 and < long.MaxValue
        ? (long)Math.Ceiling(value.Value) : null;
}
