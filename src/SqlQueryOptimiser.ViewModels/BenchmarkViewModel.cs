using System.Collections.ObjectModel;
using System.ComponentModel;
using SqlQueryOptimiser.Core;

namespace SqlQueryOptimiser.ViewModels;

public sealed class BenchmarkViewModel : INotifyPropertyChanged
{
    private readonly IIoBenchmark benchmark;
    private CancellationTokenSource? operation;

    public BenchmarkViewModel(string server, IIoBenchmark benchmark)
    {
        Server = server;
        this.benchmark = benchmark;
        RunCommand = new(RunAsync, () => IsIdle);
        CancelCommand = new(() => { Cancel(); return Task.CompletedTask; }, () => !IsIdle);
    }

    public string Server { get; }
    public AsyncCommand RunCommand { get; }
    public AsyncCommand CancelCommand { get; }
    public bool IsIdle => operation == null;
    public IReadOnlyList<int> Sizes => BenchmarkResult.Sizes;
    public ObservableCollection<BenchmarkResult> Results { get; } = [];
    public event PropertyChangedEventHandler? PropertyChanged;

    public int Pages
    {
        get;
        set
        {
            if (!Sizes.Contains(value) || !IsIdle || field == value) return;
            field = value;
            PropertyChanged?.Invoke(this, new(nameof(Pages)));
            PropertyChanged?.Invoke(this, new(nameof(Storage)));
        }
    } = 100;

    public bool IncludeSmaller { get; set; } = true;
    public string Storage => $"Largest table: {Pages * 8d / 1024:N2} MiB of leaf pages, plus indexes, sorting and log space in tempdb.";
    public string Status
    {
        get;
        private set { field = value; PropertyChanged?.Invoke(this, new(nameof(Status))); }
    } = "Ready";

    public void Cancel() => operation?.Cancel();

    private async Task RunAsync()
    {
        var targets = Sizes.Where(n => n == Pages || (IncludeSmaller && n < Pages)).ToArray();
        using var source = new CancellationTokenSource();
        operation = source;
        Refresh();
        Results.Clear();
        try
        {
            foreach (var target in targets)
            {
                source.Token.ThrowIfCancellationRequested();
                Status = $"Preparing and timing {target:N0} pages ({Results.Count + 1} of {targets.Length})…";
                var result = await benchmark.RunAsync(target, source.Token);
                source.Token.ThrowIfCancellationRequested();
                Results.Add(result);
            }
            Status = "Complete";
        }
        catch (OperationCanceledException) { Status = "Cancelled"; }
        catch (Exception error) { Status = $"Benchmark failed: {error.Message}"; }
        finally
        {
            operation = null;
            Refresh();
        }
    }

    private void Refresh()
    {
        PropertyChanged?.Invoke(this, new(nameof(IsIdle)));
        RunCommand.Refresh();
        CancelCommand.Refresh();
    }
}
