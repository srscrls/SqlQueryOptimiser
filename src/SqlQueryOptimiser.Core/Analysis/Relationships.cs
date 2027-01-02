namespace SqlQueryOptimiser.Core.Analysis;

public enum RelationshipKind { ForeignKey, UniqueIndex }
public sealed record RelationshipFinding(string Scope, RelationshipKind Kind, string Relationship,
    string Status, string Name, string Reason, string CheckSql, string ProposalSql,
    long? Violations = null, long? AffectedRows = null)
{
    public string CheckResult => Violations switch
    {
        null when CheckSql.Length == 0 => "Unavailable",
        null => "Not checked",
        0 => "Clear",
        _ => "Violations"
    };
    public string Units => Kind == RelationshipKind.ForeignKey ? "Orphan rows" : "Duplicate keys";
}

public sealed record RelationshipImpact(string Scope, string Alias, string Table, string Reason,
    long? ScanPages, int? LookupPages, string Requirements);

public sealed record RelationshipReport(IReadOnlyList<RelationshipFinding> Findings,
    IReadOnlyList<RelationshipImpact> Impact, bool Checked = false)
{
    public static RelationshipReport Empty { get; } = new([], []);
    public long? ScanPages => Impact.Any(i => i.ScanPages == null) ? null : Impact.Sum(i => i.ScanPages);
}

public interface IRelationshipValidator
{
    Task<RelationshipReport> ValidateAsync(ServerConnection server, string database, ExpandedQuery query,
        CancellationToken token);
}
