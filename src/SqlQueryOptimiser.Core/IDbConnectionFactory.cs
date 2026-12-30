using System.Data.Common;

namespace SqlQueryOptimiser.Core;

public interface IDbConnectionFactory
{
    // The caller owns and disposes the returned connection.
    Task<DbConnection> OpenAsync(CancellationToken cancellationToken = default);
}
