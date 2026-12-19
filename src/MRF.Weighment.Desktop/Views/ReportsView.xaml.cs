using System.ComponentModel;
using System.Windows;
using Microsoft.Win32;
using MRF.Weighment.Desktop.ViewModels;

namespace MRF.Weighment.Desktop.Views;

public partial class ReportsView : System.Windows.Controls.UserControl
{
    public ReportsView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.OldValue is ReportsViewModel old)
        {
            old.PropertyChanged -= OnViewModelPropertyChanged;
        }

        if (e.NewValue is ReportsViewModel viewModel)
        {
            viewModel.PropertyChanged += OnViewModelPropertyChanged;
            ShowUnitInHeaders(viewModel.UnitLabel);
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ReportsViewModel.UnitLabel) && sender is ReportsViewModel viewModel)
        {
            ShowUnitInHeaders(viewModel.UnitLabel);
        }
    }

    /// <summary>Weight columns say which unit the site shows (kg or MT).</summary>
    private void ShowUnitInHeaders(string unit)
    {
        GrossColumn.Header = $"Gross ({unit})";
        TareColumn.Header = $"Tare ({unit})";
        NetColumn.Header = $"Net ({unit})";
        TypeNetColumn.Header = $"Total net ({unit})";
    }

    private async void OnExportExcel(object sender, RoutedEventArgs e)
    {
        if (DataContext is not ReportsViewModel viewModel)
        {
            return;
        }

        var dialog = new SaveFileDialog { Title = "Save weighment report", Filter = "Excel workbook (*.xlsx)|*.xlsx", FileName = viewModel.SuggestedExportName };
        if (dialog.ShowDialog() == true)
        {
            await viewModel.ExportToExcelAsync(dialog.FileName).ConfigureAwait(true);
        }
    }
}
