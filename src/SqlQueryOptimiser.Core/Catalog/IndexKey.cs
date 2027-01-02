namespace SqlQueryOptimiser.Core.Analysis;

public sealed record IndexKey(string Column, bool Descending = false);
