using System.Diagnostics;
using System.Windows;
using System.Windows.Navigation;
using AcmeDeck.ViewModels;

namespace AcmeDeck.Views;

public partial class TakeOverAllWindow : Window
{
    private readonly TakeOverAllViewModel _viewModel;

    public TakeOverAllWindow(TakeOverAllViewModel viewModel)
    {
        InitializeComponent();
        DataContext = _viewModel = viewModel;
        viewModel.Owner = this;
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        if (_viewModel.IsChecking)
        {
            e.Cancel = true;
            return;
        }
        base.OnClosing(e);
    }

    private void OnNavigate(object sender, RequestNavigateEventArgs e)
    {
        Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true });
        e.Handled = true;
    }
}
