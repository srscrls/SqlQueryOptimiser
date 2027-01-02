using SqlQueryOptimiser.Core;
using SqlQueryOptimiser.ViewModels;

namespace SqlQueryOptimiser.Tests;

public class CalibrationViewModelTests : ICalibrationTargets, IPhysicalBenchmark, ICalibrationStore
{
    private readonly CalibrationKey key = new("SERVER", "HOST", Guid.NewGuid());
    private readonly Guid other = Guid.NewGuid();
    private CalibrationProfile? saved;
    private bool wait;
    private bool failSave;
    private bool remote;
    private int runs;

    Task<CalibrationTarget> ICalibrationTargets.ResolveAsync(string? folder, CancellationToken token)
    {
        if (remote) throw new InvalidOperationException("Wrong host");
        return Task.FromResult(new CalibrationTarget(folder == "other" ? key with { VolumeId = other } : key, folder ?? "default"));
    }

    Task<CalibrationProfile?> ICalibrationStore.LoadAsync(CalibrationKey target, CancellationToken token) =>
        Task.FromResult(saved?.Key == target ? saved : null);

    Task ICalibrationStore.SaveAsync(CalibrationProfile profile, CancellationToken token)
    {
        if (failSave) throw new IOException("Disk full");
        saved = profile;
        return Task.CompletedTask;
    }

    async Task<IReadOnlyList<ReadSample>> IPhysicalBenchmark.RunAsync(CalibrationTarget target, IProgress<int> completed, CancellationToken token)
    {
        runs++;
        if (wait) await Task.Delay(Timeout.Infinite, token);
        return StorageCalibrationTests.Samples();
    }

    private CalibrationViewModel Create() => new(this, this, this);

    [Fact]
    public async Task SavesOnSuccessAndReloadsByVolumeWithoutRerunning()
    {
        var model = Create();
        Assert.False(model.RunCommand.CanExecute(null));
        await model.SelectFolderAsync(null);
        Assert.True(model.RunCommand.CanExecute(null));
        Assert.Empty(model.Rows);
        await model.RunCommand.ExecuteAsync();
        Assert.Equal(96, model.Completed);
        Assert.Equal(6, model.Rows.Count);
        Assert.Equal(key, saved?.Key);
        var reopened = Create();
        await reopened.SelectFolderAsync("another folder");
        Assert.Equal(model.Rows, reopened.Rows);
        Assert.Equal(1, runs);
        await reopened.SelectFolderAsync("other");
        Assert.Empty(reopened.Rows);
        Assert.Equal(0, reopened.Completed);
    }

    [Fact]
    public async Task CancellingPreventsOverwriteAndOverlappingRuns()
    {
        saved = CalibrationProfile.FromSamples(key, StorageCalibrationTests.Samples());
        var previous = saved;
        wait = true;
        var model = Create();
        await model.SelectFolderAsync(null);
        var running = model.RunCommand.ExecuteAsync();
        Assert.True(model.CancelCommand.CanExecute(null));
        await model.RunCommand.ExecuteAsync();
        await model.SelectFolderAsync("other");
        Assert.Equal("default", model.Folder);
        Assert.Equal(1, runs);
        await model.CancelCommand.ExecuteAsync();
        await running;
        Assert.True(model.IsIdle);
        Assert.Same(previous, saved);
        Assert.Same(previous.Rows, model.Rows);
    }

    [Fact]
    public async Task FailedSaveKeepsPreviousResultsAndAllowsRetry()
    {
        saved = CalibrationProfile.FromSamples(key, StorageCalibrationTests.Samples());
        var model = Create();
        await model.SelectFolderAsync(null);
        failSave = true;
        await model.RunCommand.ExecuteAsync();
        Assert.Contains("Disk full", model.Status);
        Assert.True(model.RunCommand.CanExecute(null));
        Assert.Same(saved.Rows, model.Rows);
    }

    [Fact]
    public async Task UnverifiedHostDisablesRunAndClearsStaleResults()
    {
        saved = CalibrationProfile.FromSamples(key, StorageCalibrationTests.Samples());
        var model = Create();
        await model.SelectFolderAsync(null);
        remote = true;
        await model.SelectFolderAsync("other");
        Assert.False(model.RunCommand.CanExecute(null));
        Assert.Empty(model.Rows);
        Assert.Contains("Wrong host", model.Status);
    }
}
