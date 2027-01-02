using System.IO;
using System.Windows.Controls;
using System.Windows.Input;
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

    private GridLength editorHeight;

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.F6 && Keyboard.Modifiers == ModifierKeys.None)
        {
            if (!e.IsRepeat) FocusResults.IsChecked = FocusResults.IsChecked != true;
            e.Handled = true;
        }
        base.OnPreviewKeyDown(e);
    }

    private void ChangeLayout(object sender, RoutedEventArgs e)
    {
        var focus = FocusResults.IsChecked == true;
        if (focus) editorHeight = EditorRow.Height;
        EditorRow.MinHeight = focus ? 0 : 105;
        EditorRow.Height = focus ? new GridLength(0) : editorHeight;
        DividerRow.Height = new GridLength(focus ? 0 : 8);
        EditorPanel.Visibility = ConnectionBar.Visibility = EditorDivider.Visibility =
            focus ? Visibility.Collapsed : Visibility.Visible;
        FocusResults.Content = focus ? "Show editor   F6" : "Focus results   F6";
    }

    private void RevealDestination(object sender, SelectionChangedEventArgs e)
    {
        if (sender == e.OriginalSource && sender is TabControl { SelectedItem: TabItem tab })
            Dispatcher.InvokeAsync(tab.BringIntoView, System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private void OpenStatistics(object sender, ExecutedRoutedEventArgs e)
    {
        if (e.Parameter is StatisticsContext context)
            new StatisticsWindow { Owner = this, DataContext = new StatisticsViewModel(context) }.ShowDialog();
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
