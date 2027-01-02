namespace SqlQueryOptimiser.Core.Analysis;

public sealed record ParsedQuery(string Sql, IReadOnlyList<ObjectReference> References);
