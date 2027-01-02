namespace SqlQueryOptimiser.Core;

public interface IQueryFileReader
{
    Task<string> ReadAsync(string path, CancellationToken cancellationToken = default);
}
