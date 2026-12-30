using System.ComponentModel;
using SqlQueryOptimiser.Core;

namespace SqlQueryOptimiser.ViewModels;

public sealed class MainViewModel(IQueryFileReader files) : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    public string Query
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            PropertyChanged?.Invoke(this, new(nameof(Query)));
        }
    } = string.Empty;

    public async Task LoadAsync(string path, CancellationToken cancellationToken = default)
        => Query = await files.ReadAsync(path, cancellationToken);
}
