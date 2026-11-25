using System.Windows;
using MRF.Weighment.Desktop.ViewModels;

namespace MRF.Weighment.Desktop.Views;

public partial class LoginWindow : Window
{
    private readonly LoginViewModel _viewModel;

    public LoginWindow(LoginViewModel viewModel)
    {
        InitializeComponent();
        DataContext = _viewModel = viewModel;
        Loaded += (_, _) => UsernameBox.Focus();
    }

    private async void OnSignIn(object sender, RoutedEventArgs e)
    {
        SignInButton.IsEnabled = false;
        try
        {
            if (await _viewModel.SignInAsync(PasswordBox.Password).ConfigureAwait(true))
            {
                DialogResult = true;
            }
            else
            {
                PasswordBox.Clear();
                PasswordBox.Focus();
            }
        }
        finally
        {
            SignInButton.IsEnabled = true;
        }
    }
}
