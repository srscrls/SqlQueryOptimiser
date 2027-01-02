using System.Windows;
using System.Windows.Controls;

namespace SqlQueryOptimiser.Wpf.Views;

public partial class ColumnsView : UserControl
{
    public ColumnsView() => InitializeComponent();

    private void OpenEstimate(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ViewModels.IndexRow { OpenEstimate: { } create } })
            new TippingPointWindow { Owner = Window.GetWindow(this), DataContext = create() }.ShowDialog();
    }
}
