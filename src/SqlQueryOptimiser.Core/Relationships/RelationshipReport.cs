namespace SqlQueryOptimiser.Core.Analysis;

public sealed record RelationshipReport(IReadOnlyList<RelationshipFinding> Findings,
    IReadOnlyList<RelationshipImpact> Impact, bool Checked = false)
{
    public static RelationshipReport Empty { get; } = new([], []);
    public long? ScanPages => Impact.Any(i => i.ScanPages == null) ? null : Impact.Sum(i => i.ScanPages);
}
