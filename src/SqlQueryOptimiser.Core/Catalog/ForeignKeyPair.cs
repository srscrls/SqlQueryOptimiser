namespace SqlQueryOptimiser.Core.Analysis;

public sealed record ForeignKeyPair(string Column, string ReferencedColumn);
