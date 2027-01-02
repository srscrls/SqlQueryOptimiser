using System.ComponentModel;
using System.Runtime.CompilerServices;
using SqlQueryOptimiser.Core;

namespace SqlQueryOptimiser.ViewModels;

public sealed class CalibrationViewModel : INotifyPropertyChanged
{
    private readonly ICalibrationTargets targets;
    private readonly IPhysicalBenchmark benchmark;
    private readonly ICalibrationStore store;
    private CancellationTokenSource? operation;
    private CalibrationTarget? target;
    private CalibrationProfile? profile;

    public CalibrationViewModel(ICalibrationTargets targets, IPhysicalBenchmark benchmark, ICalibrationStore store)
    {
        this.targets = targets;
        this.benchmark = benchmark;
        this.store = store;
        RunCommand = new(RunAsync, () => IsIdle && target != null);
        CancelCommand = new(() => { Cancel(); return Task.CompletedTask; }, () => !IsIdle);
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    public AsyncCommand RunCommand { get; }
    public AsyncCommand CancelCommand { get; }
    public bool IsIdle => operation == null;
    public string Folder => target?.Folder ?? "";
    public string Volume => target == null ? "Local volume" : $"{target.Key.Host}   ·   {target.Key.VolumeId:D}";
    public IReadOnlyList<StorageFactors> Rows => profile?.Rows ?? [];
    public string Saved => profile == null ? "No saved calibration" : $"Saved {profile.MeasuredAt.ToLocalTime():g}";
    public int PassCount => CalibrationProfile.PassCount;
    public string Status
    {
        get;
        private set { field = value; Changed(); }
    } = "Select a local folder.";

    public int Completed
    {
        get;
        private set { field = value; Changed(); }
    }

    public void Cancel() => operation?.Cancel();

    public Task SelectFolderAsync(string? folder) => PerformAsync(async source =>
    {
        target = null;
        Show(null);
        Status = "Checking SQL Server host and volume…";
        var selected = await targets.ResolveAsync(folder, source.Token);
        source.Token.ThrowIfCancellationRequested();
        target = selected;
        Changed(nameof(Folder));
        Changed(nameof(Volume));
        var saved = await store.LoadAsync(selected.Key, source.Token);
        source.Token.ThrowIfCancellationRequested();
        Show(saved);
        Status = saved == null ? "Ready to calibrate this volume." : "Loaded the last complete calibration.";
    });

    private Task RunAsync() => PerformAsync(async source =>
    {
        var selected = target!;
        Status = "Preparing temporary file…";
        var progress = new Progress<int>(count =>
        {
            if (operation != source || source.IsCancellationRequested) return;
            Completed = count;
            Status = $"Measured {count} of {PassCount} passes";
        });
        var samples = await benchmark.RunAsync(selected, progress, source.Token);
        source.Token.ThrowIfCancellationRequested();
        var result = CalibrationProfile.FromSamples(selected.Key, samples);
        await store.SaveAsync(result, source.Token);
        Show(result);
        Completed = PassCount;
        Status = "Calibration complete and saved.";
    });

    private async Task PerformAsync(Func<CancellationTokenSource, Task> action)
    {
        if (!IsIdle) return;
        using var source = new CancellationTokenSource();
        operation = source;
        Completed = 0;
        Refresh();
        try { await action(source); }
        catch (OperationCanceledException) { Status = "Cancelled. Saved results were preserved."; }
        catch (Exception ex) { Status = $"Calibration error: {ex.Message}"; }
        finally { operation = null; Refresh(); }
    }

    private void Show(CalibrationProfile? value)
    {
        profile = value;
        Changed(nameof(Rows));
        Changed(nameof(Saved));
        Changed(nameof(Folder));
        Changed(nameof(Volume));
    }

    private void Refresh()
    {
        Changed(nameof(IsIdle));
        RunCommand.Refresh();
        CancelCommand.Refresh();
    }

    private void Changed([CallerMemberName] string? property = null) =>
        PropertyChanged?.Invoke(this, new(property));
}
