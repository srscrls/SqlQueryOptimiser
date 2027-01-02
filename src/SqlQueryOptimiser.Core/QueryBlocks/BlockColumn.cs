namespace SqlQueryOptimiser.Core.Analysis;

public sealed record BlockColumn(string Name, string Type, int? Bytes, bool? Nullable,
    IReadOnlyList<string> Origins, double? DistinctValues = null)
{
    public int? MaxBytes { get; init; }
    public string Lineage => string.Join(", ", Origins);
}
