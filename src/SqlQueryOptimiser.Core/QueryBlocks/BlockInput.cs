namespace SqlQueryOptimiser.Core.Analysis;

public sealed record BlockInput(string Alias, string Source, int? BlockId, long? Rows)
{
    public ReferenceId? Reference { get; init; }
}
