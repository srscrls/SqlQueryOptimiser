namespace SqlQueryOptimiser.Core.Analysis;

public sealed record JoinStep(int Number, ReferenceId Reference, string Table, string Algorithm, string Index, string Access,
    double OutputRows, double Pages, double? LoopPages = null, double? HashPages = null, string? Condition = null)
{
    public string? Scope { get; init; }
    public bool IsAggregate { get; init; }
    public JoinCalculation? Calculation { get; init; }
    public IndexCost? Path { get; init; }
    public AccessCondition? ProbeCondition { get; init; }
    public HashBuild? Build { get; init; }
    public double RowsRead { get; init; }
    public IndexUnion? Union { get; init; }
    public IndexIntersection? Intersection { get; init; }
    public IReadOnlyList<IndexCost> Branches => Intersection?.Branches ?? Union?.Branches ?? [];
}
