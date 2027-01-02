namespace SqlQueryOptimiser.Core.Analysis;

public sealed record RelationshipImpact(string Scope, string Alias, string Table, string Reason,
    long? ScanPages, int? LookupPages, string Requirements);
