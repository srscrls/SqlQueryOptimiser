namespace SqlQueryOptimiser.Core.Analysis;

/// <summary>Resolve recursively. Report cycles and opaque modules, preserving unresolved references.</summary>
public interface IQueryExpander
{
    Task<ExpandedQuery> ExpandAsync(ParsedQuery query, CancellationToken cancellationToken = default);
}
