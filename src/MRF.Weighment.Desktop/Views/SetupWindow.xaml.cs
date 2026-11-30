using System.Windows;
using MRF.Weighment.Desktop.ViewModels;

namespace MRF.Weighment.Desktop.Views;

public partial class SetupWindow : Window
{
    private readonly SetupViewModel _viewModel;

    public SetupWindow(SetupViewModel viewModel)
    {
        InitializeComponent();
        DataContext = _viewModel = viewModel;
        viewModel.PasswordGenerated += (_, password) => PasswordBox.Password = ConfirmBox.Password = password;
    }

    private void OnNext(object sender, RoutedEventArgs e) => _viewModel.TryNext();

    // PasswordBox does not support binding by design; passwords go straight to the view model call.
    private async void OnSetUp(object sender, RoutedEventArgs e)
    {
        SetUpButton.IsEnabled = false;
        try
        {
            if (await _viewModel.ProvisionAsync(PasswordBox.Password, ConfirmBox.Password).ConfigureAwait(true))
            {
                DialogResult = true;
            }
        }
        finally
        {
            SetUpButton.IsEnabled = true;
        }
    }
}
