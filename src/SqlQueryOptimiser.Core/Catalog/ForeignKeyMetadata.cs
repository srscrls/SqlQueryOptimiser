namespace SqlQueryOptimiser.Core.Analysis;

public sealed record ForeignKeyMetadata(string Name, ObjectName Target, IReadOnlyList<ForeignKeyPair> Columns,
    bool Trusted, bool Disabled);
