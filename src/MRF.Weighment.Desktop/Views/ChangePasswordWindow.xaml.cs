using System.Windows;
using MRF.Weighment.Desktop.ViewModels;

namespace MRF.Weighment.Desktop.Views;

public partial class ChangePasswordWindow : Window
{
    private readonly ChangePasswordViewModel _viewModel;

    public ChangePasswordWindow(ChangePasswordViewModel viewModel)
    {
        InitializeComponent();
        DataContext = _viewModel = viewModel;
        Loaded += (_, _) => CurrentBox.Focus();
    }

    private async void OnChange(object sender, RoutedEventArgs e)
    {
        ChangeButton.IsEnabled = false;
        try
        {
            if (await _viewModel.ChangeAsync(CurrentBox.Password, NewBox.Password, ConfirmBox.Password).ConfigureAwait(true))
            {
                DialogResult = true;
            }
        }
        finally
        {
            ChangeButton.IsEnabled = true;
        }
    }
}
