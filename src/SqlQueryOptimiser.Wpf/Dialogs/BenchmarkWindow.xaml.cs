using System.Windows;
using Microsoft.Win32;
using SqlQueryOptimiser.ViewModels;

namespace SqlQueryOptimiser.Wpf;

public partial class BenchmarkWindow : Window
{
    private readonly BenchmarkViewModel model;

    private readonly CalibrationViewModel calibration;
    private bool initialised;

    public BenchmarkWindow(BenchmarkViewModel model, CalibrationViewModel calibration)
    {
        InitializeComponent();
        DataContext = this.model = model;
        CalibrationPanel.DataContext = this.calibration = calibration;
        Closed += (_, _) =>
        {
            model.Cancel();
            calibration.Cancel();
        };
    }

    private async void LoadTarget(object sender, RoutedEventArgs e)
    {
        if (initialised) return;
        initialised = true;
        await calibration.SelectFolderAsync(null);
    }

    private async void ChooseFolder(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFolderDialog { Title = "Choose a folder on the volume to calibrate" };
        if (picker.ShowDialog(this) == true)
            await calibration.SelectFolderAsync(picker.FolderName);
    }

    private async void Run(object sender, RoutedEventArgs e)
    {
        if (model.Pages >= 100_000 && MessageBox.Show(this,
            $"Run on {model.Server}? {model.Storage}\nThis may affect other sessions and grow tempdb files.",
            Title, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
            return;
        await model.RunCommand.ExecuteAsync();
    }
}
