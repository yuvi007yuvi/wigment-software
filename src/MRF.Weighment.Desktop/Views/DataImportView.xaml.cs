using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using MRF.Weighment.Desktop.ViewModels;

namespace MRF.Weighment.Desktop.Views;

public partial class DataImportView : UserControl
{
    public DataImportView()
    {
        InitializeComponent();
    }

    private async void OnImport(object sender, RoutedEventArgs e)
    {
        if (DataContext is not DataImportViewModel vm)
        {
            return;
        }

        var dialog = new OpenFileDialog { Title = "Import project data", Filter = "Excel or CSV (*.xlsx;*.csv)|*.xlsx;*.csv|All files|*.*" };
        if (dialog.ShowDialog() == true)
        {
            await vm.ImportFileAsync(dialog.FileName);
        }
    }

    private async void OnChooseSheet(object sender, RoutedEventArgs e)
    {
        if (DataContext is not DataImportViewModel vm)
        {
            return;
        }

        var dialog = new OpenFileDialog { Title = "Weighbridge sheet", Filter = "Excel or CSV (*.xlsx;*.csv)|*.xlsx;*.csv|All files|*.*" };
        if (dialog.ShowDialog() == true)
        {
            await vm.SlipReplace.PreviewAsync(dialog.FileName);
        }
    }

    private async void OnReplaceSlips(object sender, RoutedEventArgs e)
    {
        if (DataContext is DataImportViewModel vm)
        {
            await vm.SlipReplace.ReplaceAsync();
        }
    }

    private void OnTemplate(object sender, RoutedEventArgs e)
    {
        if (DataContext is not DataImportViewModel vm)
        {
            return;
        }

        var dialog = new SaveFileDialog { Title = "Save blank template", Filter = "CSV (*.csv)|*.csv", FileName = vm.SelectedKind.Kind + "-template.csv" };
        if (dialog.ShowDialog() == true)
        {
            vm.TrySaveTemplate(dialog.FileName);
        }
    }
}
