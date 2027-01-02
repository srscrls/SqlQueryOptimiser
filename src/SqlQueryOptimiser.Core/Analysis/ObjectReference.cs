namespace SqlQueryOptimiser.Core.Analysis;

public sealed record ObjectReference(
    ReferenceId Id,
    ObjectName Name,
    string? Alias,
    ReferenceId? ExpandedFrom = null);
