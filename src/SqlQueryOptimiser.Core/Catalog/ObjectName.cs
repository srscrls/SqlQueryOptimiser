namespace SqlQueryOptimiser.Core.Analysis;

/// <summary>Unquoted identifier parts. Preserve case and resolve names using database collation.</summary>
public sealed record ObjectName(string Name, string? Schema = null, string? Database = null, string? Server = null);
