using SqlQueryOptimiser.Core;
using SqlQueryOptimiser.Infrastructure;

namespace SqlQueryOptimiser.Tests;

public class StorageCalibrationTests : IDisposable
{
    private readonly string folder = Directory.CreateTempSubdirectory("SqlCalibration-").FullName;
    private readonly CalibrationKey key = new("localhost", "PC", Guid.NewGuid());

    internal static ReadSample[] Samples() =>
        (from depth in CalibrationProfile.Depths
         from round in Enumerable.Range(1, 4)
         from block in new[] { 8, 64 }
         from random in new[] { false, true }
         let time = new[] { 100d, 3, 1, 5 }[round - 1] * (block == 8 ? 4 : 1) * (random ? 2 : 1)
         select new ReadSample(block, depth, round, random, time)).ToArray();

    [Fact]
    public void CalculatesMedianPerPatternAndEqualByteFactors()
    {
        var result = CalibrationProfile.FromSamples(key, Samples());
        Assert.Equal([1, 2, 4, 8, 16, 32], result.Rows.Select(r => r.Depth));
        Assert.All(result.Rows, row =>
        {
            Assert.Equal(16, row.Sequential8Ms);
            Assert.Equal(4, row.Sequential64Ms);
            Assert.Equal(2, row.Factor8);
            Assert.Equal(2, row.Factor64);
            Assert.Equal(8, row.Random8ToSequential64);
        });
    }

    [Fact]
    public void RejectsIncompleteDuplicateOrInvalidPasses()
    {
        var samples = Samples();
        Assert.Throws<InvalidDataException>(() => CalibrationProfile.FromSamples(key, samples[1..]));
        samples[0] = samples[1];
        Assert.Throws<InvalidDataException>(() => CalibrationProfile.FromSamples(key, samples));
        samples = Samples();
        samples[0] = samples[0] with { Milliseconds = double.NaN };
        Assert.Throws<InvalidDataException>(() => CalibrationProfile.FromSamples(key, samples));
    }

    [Fact]
    public async Task ProfilesSurviveRestartAndSeparateServersHostsAndVolumes()
    {
        var store = new JsonCalibrationStore(folder);
        var profile = CalibrationProfile.FromSamples(key, Samples());
        await store.SaveAsync(profile, default);
        var reopened = new JsonCalibrationStore(folder);
        var saved = await reopened.LoadAsync(key with { Server = " LOCALHOST " }, default);
        Assert.NotNull(saved);
        Assert.Equal(profile.Rows.ToArray(), saved.Rows.ToArray());
        Assert.Equal(profile.MeasuredAt, saved.MeasuredAt);
        Assert.Null(await reopened.LoadAsync(key with { Server = "localhost\\second" }, default));
        Assert.Null(await reopened.LoadAsync(key with { Host = "other" }, default));
        Assert.Null(await reopened.LoadAsync(key with { VolumeId = Guid.NewGuid() }, default));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.SaveAsync(profile, new(true)));
        Assert.Single(Directory.GetFiles(folder));
    }

    [Fact]
    public async Task WrongKeyOrIncompleteProfileCannotReplaceSavedResults()
    {
        var store = new JsonCalibrationStore(folder);
        var profile = CalibrationProfile.FromSamples(key, Samples());
        await store.SaveAsync(profile, default);
        Assert.Throws<InvalidDataException>(() => profile.Validate(key with { Server = "other" }));
        await Assert.ThrowsAsync<InvalidDataException>(() => store.SaveAsync(profile with { Rows = [] }, default));
        Assert.NotNull(await store.LoadAsync(key, default));
    }

    [Fact]
    public void WindowsPilotReadsAllCasesAndCleansUpAfterCancellation()
    {
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess) return;
        var target = new CalibrationTarget(key with { VolumeId = WindowsVolume.Resolve(folder) }, folder);
        using var cancel = new CancellationTokenSource();
        var samples = PhysicalBenchmark.Measure(target, 8 * 1024 * 1024, new ProgressSink(_ => { }), default);
        Assert.Equal(96, samples.Count);
        Assert.All(samples, s => Assert.True(s.Milliseconds > 0));
        Assert.Empty(Directory.GetFiles(folder));
        Assert.Throws<OperationCanceledException>(() => PhysicalBenchmark.Measure(target, 8 * 1024 * 1024,
            new ProgressSink(_ => cancel.Cancel()), cancel.Token));
        Assert.Empty(Directory.GetFiles(folder));
    }

    private sealed class ProgressSink(Action<int> onProgress) : IProgress<int>
    {
        public void Report(int value) => onProgress(value);
    }

    public void Dispose() => Directory.Delete(folder, recursive: true);
}
