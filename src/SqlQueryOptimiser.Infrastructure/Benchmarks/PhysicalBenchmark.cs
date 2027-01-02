using SqlQueryOptimiser.Core;

namespace SqlQueryOptimiser.Infrastructure;

public sealed class PhysicalBenchmark : IPhysicalBenchmark
{
    public Task<IReadOnlyList<ReadSample>> RunAsync(CalibrationTarget target, IProgress<int> completed,
        CancellationToken token) => Task.Run(() => Measure(target, CalibrationProfile.FileBytes, completed, token), token);

    internal static IReadOnlyList<ReadSample> Measure(CalibrationTarget target, int length, IProgress<int> completed,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (length < 8 * 1024 * 1024 || length % 65536 != 0) throw new ArgumentOutOfRangeException(nameof(length));
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess)
            throw new PlatformNotSupportedException("Calibration requires 64-bit Windows.");

        using var session = new UnbufferedReadSession(target, length, token);
        var samples = new List<ReadSample>(CalibrationProfile.PassCount);
        var rng = new Random(15137);
        var cases = (from block in new[] { 8192, 65536 }
                     from depth in CalibrationProfile.Depths
                     select (block, depth)).ToArray();
        for (var round = 1; round <= CalibrationProfile.Rounds; round++)
        {
            rng.Shuffle(cases);
            foreach (var (block, depth) in cases)
            {
                var count = length / block;
                var ascending = Enumerable.Range(0, count).ToArray();
                var random = (int[])ascending.Clone();
                rng.Shuffle(random);
                for (var side = 0; side < 2; side++)
                {
                    token.ThrowIfCancellationRequested();
                    var shuffled = (round + side) % 2 == 0;
                    var order = shuffled ? random : ascending;
                    session.Pass(block, depth, order, 8 * 1024 * 1024 / block, token);
                    var seconds = session.Pass(block, depth, order, count, token);
                    samples.Add(new(block / 1024, depth, round, shuffled, seconds * 1000));
                    completed.Report(samples.Count);
                }
            }
        }
        return samples;
    }
}
