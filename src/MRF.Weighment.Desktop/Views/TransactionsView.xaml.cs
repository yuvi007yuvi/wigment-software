using System.Windows;
using Microsoft.Win32;
using MRF.Weighment.Desktop.ViewModels;

namespace MRF.Weighment.Desktop.Views;

public partial class TransactionsView : System.Windows.Controls.UserControl
{
    public TransactionsView()
    {
        InitializeComponent();
    }

    private void OnExportSummary(object sender, RoutedEventArgs e)
    {
        if (DataContext is not TransactionsViewModel vm)
        {
            return;
        }

        var dialog = new SaveFileDialog { Title = "Save operator summary", Filter = "Excel workbook (*.xlsx)|*.xlsx", FileName = vm.SuggestedExportName };
        if (dialog.ShowDialog() == true)
        {
            vm.ExportOperatorSummary(dialog.FileName);
        }
    }
}
