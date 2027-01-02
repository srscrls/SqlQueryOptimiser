namespace SqlQueryOptimiser.Core.Analysis;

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
