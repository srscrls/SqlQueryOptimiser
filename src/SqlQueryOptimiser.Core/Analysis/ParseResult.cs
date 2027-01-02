namespace SqlQueryOptimiser.Core.Analysis;

/// <summary>Query is null when parsing failed.</summary>
public sealed record ParseResult(ParsedQuery? Query, IReadOnlyList<Diagnostic> Diagnostics);
