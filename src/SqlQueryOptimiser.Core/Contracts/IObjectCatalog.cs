namespace SqlQueryOptimiser.Core.Analysis;

/// <summary>Scoped to the selected SQL Server database. Return null for an unresolved name.</summary>
public interface IObjectCatalog
{
    Task<ObjectMetadata?> FindAsync(ObjectName name, CancellationToken cancellationToken = default);
}
