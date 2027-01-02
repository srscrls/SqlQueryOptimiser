namespace SqlQueryOptimiser.Core;

public interface IPhysicalBenchmark
{
    Task<IReadOnlyList<ReadSample>> RunAsync(CalibrationTarget target, IProgress<int> completed, CancellationToken token);
}
