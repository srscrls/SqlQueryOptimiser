using System.IO;
using SqlQueryOptimiser.Core.Analysis;
using System.Windows;
using Microsoft.Win32;
using SqlQueryOptimiser.Infrastructure;
using SqlQueryOptimiser.ViewModels;

namespace SqlQueryOptimiser.Wpf;

public partial class MainWindow : Window
{
    private readonly MainViewModel viewModel;

    public MainWindow()
    {
        InitializeComponent();
        var browser = new SqlDatabaseBrowser();
        var service = new DependencyService(browser, new ScriptDomQueryParser(), new ScriptDomDependencyAnalyser());
        viewModel = new MainViewModel(new QueryFileReader(), browser, service, new OptimisedSqlGenerator(),
            new SqlQueryComparisonService(), new RecommendationsViewModel(
                new IndexRecommender(new IndexSizeEstimator()), new IndexScenarioOptimiser(new IndexAnalyser()),
                new IndexScriptGenerator()));
        DataContext = viewModel;
        Closed += (_, _) => viewModel.Cancel();
    }

    private void OpenStatistics(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: StatisticsContext context })
            new StatisticsWindow { Owner = this, DataContext = new StatisticsViewModel(context) }.ShowDialog();
    }

    private void OpenEstimate(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: IndexRow { OpenEstimate: { } create } })
            new TippingPointWindow { Owner = this, DataContext = create() }.ShowDialog();
    }

    private void OpenBenchmark(object sender, RoutedEventArgs e)
    {
        var connection = viewModel.Connection;
        var model = new BenchmarkViewModel(connection.Name, SqlDatabaseBrowser.CreateBenchmark(connection));
        var calibration = new CalibrationViewModel(SqlDatabaseBrowser.CalibrationTargets(connection),
            new PhysicalBenchmark(), new JsonCalibrationStore());
        new BenchmarkWindow(model, calibration) { Owner = this }.ShowDialog();
    }

    private async void OpenFile(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Filter = "SQL scripts (*.sql)|*.sql" };
        if (dialog.ShowDialog(this) != true) return;

        if (viewModel.Query.Length > 0 &&
            MessageBox.Show(this, "Replace the current query? Unsaved edits will be lost.",
                Title, MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
            return;

        IsEnabled = false;
        try
        {
            await viewModel.LoadAsync(dialog.FileName);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(this, error.Message, Title, MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            IsEnabled = true;
        }
    }
}
