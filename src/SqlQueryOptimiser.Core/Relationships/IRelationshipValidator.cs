namespace SqlQueryOptimiser.Core.Analysis;

public interface IRelationshipValidator
{
    Task<RelationshipReport> ValidateAsync(ServerConnection server, string database, ExpandedQuery query,
        CancellationToken token);
}
