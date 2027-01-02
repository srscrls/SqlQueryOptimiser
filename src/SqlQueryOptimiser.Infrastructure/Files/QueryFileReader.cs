using SqlQueryOptimiser.Core;

namespace SqlQueryOptimiser.Infrastructure;

public sealed class QueryFileReader : IQueryFileReader
{
    public Task<string> ReadAsync(string path, CancellationToken cancellationToken = default)
        => File.ReadAllTextAsync(path, cancellationToken);
}
