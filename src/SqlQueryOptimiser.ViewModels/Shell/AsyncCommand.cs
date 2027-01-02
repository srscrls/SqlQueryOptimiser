using System.Windows.Input;

namespace SqlQueryOptimiser.ViewModels;

public sealed class AsyncCommand(Func<Task> execute, Func<bool> enabled) : ICommand
{
    public event EventHandler? CanExecuteChanged;
    public void Refresh() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
    public bool CanExecute(object? parameter) => enabled();
    public Task ExecuteAsync() => enabled() ? execute() : Task.CompletedTask;
    public async void Execute(object? parameter) => await ExecuteAsync();
}
