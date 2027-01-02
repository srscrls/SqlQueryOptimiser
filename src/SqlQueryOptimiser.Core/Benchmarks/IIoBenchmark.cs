namespace SqlQueryOptimiser.Core;

public interface IIoBenchmark
{
    Task<BenchmarkResult> RunAsync(int pages, CancellationToken token);
}
