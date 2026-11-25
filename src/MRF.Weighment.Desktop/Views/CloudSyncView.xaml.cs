using System.Windows;
using System.Windows.Controls;
using MRF.Weighment.Desktop.ViewModels;

namespace MRF.Weighment.Desktop.Views;

public partial class CloudSyncView : UserControl
{
    public CloudSyncView()
    {
        InitializeComponent();
    }

    private async void OnSave(object sender, RoutedEventArgs e)
    {
        if (DataContext is CloudSyncViewModel viewModel)
        {
            await viewModel.SaveAndTestAsync(PasswordBox.Password).ConfigureAwait(true);
            PasswordBox.Clear();
        }
    }
}
