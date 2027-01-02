namespace SqlQueryOptimiser.Core.Analysis;

public sealed record RequiredColumn(string Name, IReadOnlySet<ColumnUse> Uses);
