namespace SqlQueryOptimiser.Core.Analysis;

public sealed record IndexCost(string Index, bool Seek, bool Lookup, bool Heap,
    long? RowsRead, long? LookupRows, long? IndexPages, decimal? LookupPages)
{
    public SeekAssessment? Assessment { get; init; }
    public int? Probes { get; init; }
    public IndexUnion? Union { get; init; }
    public IndexIntersection? Intersection { get; init; }
    public IReadOnlyList<IndexCost> Branches => Intersection?.Branches ?? Union?.Branches ?? [];
    public string Access => Intersection != null ? "Index intersection" : Union != null ? "Index union"
        : Seek ? "Seek" : "Scan";
    public decimal? Pages => IndexPages + LookupPages;
}
