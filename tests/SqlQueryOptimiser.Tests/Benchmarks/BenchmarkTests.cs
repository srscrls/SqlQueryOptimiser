using SqlQueryOptimiser.Core;
using SqlQueryOptimiser.Infrastructure;
using SqlQueryOptimiser.ViewModels;

namespace SqlQueryOptimiser.Tests;

public class BenchmarkTests
{
    [Fact]
    public async Task OnlySmallestSizeRunsByDefault()
    {
        var fake = new FakeBenchmark();
        var model = new BenchmarkViewModel("test", fake);
        await model.RunCommand.ExecuteAsync();
        Assert.Equal([100], fake.Requests);
        Assert.Equal(2.5, Assert.Single(model.Results).Factor);
        Assert.True(model.IsIdle);
        Assert.Null(new BenchmarkResult(100, 0, 2).Factor);
    }

    [Fact]
    public async Task SelectedSizesRunInOrderAndNewRunReplacesPreviousResults()
    {
        var fake = new FakeBenchmark();
        var model = new BenchmarkViewModel("test", fake) { Pages = 1_000_000 };
        await model.RunCommand.ExecuteAsync();
        Assert.Equal([100, 1000, 10000, 100000, 1000000], fake.Requests);
        model.IncludeSmaller = false;
        model.Pages = 1000;
        await model.RunCommand.ExecuteAsync();
        Assert.Equal(1000, Assert.Single(model.Results).Pages);
    }

    [Fact]
    public async Task CancelPreventsFurtherRunsAndAllowsRetry()
    {
        var fake = new FakeBenchmark { Wait = true };
        var model = new BenchmarkViewModel("test", fake) { Pages = 10000 };
        var pending = model.RunCommand.ExecuteAsync();
        Assert.False(model.IsIdle);
        await model.RunCommand.ExecuteAsync();
        await model.CancelCommand.ExecuteAsync();
        await pending;
        Assert.Equal([100], fake.Requests);
        Assert.Empty(model.Results);
        Assert.True(model.RunCommand.CanExecute(null));
        Assert.Equal("Cancelled", model.Status);
    }

    [Fact]
    public async Task RejectsUnsupportedSizesBeforeConnecting()
    {
        var service = new SqlIoBenchmark(new SqlConnectionFactory(""));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => service.RunAsync(123, default));
    }

    [LocalDbFact]
    public async Task RunsBothWorkloadsOnSmallTemporaryTables()
    {
        var service = SqlDatabaseBrowser.CreateBenchmark(new(@"(localdb)\MSSQLLocalDB"));
        foreach (var pages in new[] { 100, 1000 })
        {
            var result = await service.RunAsync(pages, default);
            Assert.Equal(pages, result.Pages);
            Assert.True(result.ScanMilliseconds > 0 && result.SeekMilliseconds > 0);
            Assert.True(result.Factor > 0);
        }
    }

    private sealed class FakeBenchmark : IIoBenchmark
    {
        public List<int> Requests { get; } = [];
        public bool Wait { get; init; }
        public async Task<BenchmarkResult> RunAsync(int pages, CancellationToken token)
        {
            Requests.Add(pages);
            if (Wait) await Task.Delay(Timeout.Infinite, token);
            return new(pages, 2, 5);
        }
    }
}
