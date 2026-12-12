using System.Windows;
using Microsoft.Win32;
using MRF.Weighment.Desktop.ViewModels;

namespace MRF.Weighment.Desktop.Views;

/// <summary>
/// Slip preview. It sizes itself to the screen's work area (never taller or wider than it) and scales the
/// slip down to fit, so the whole slip and the buttons are always visible. Print sends the slip straight to
/// the default printer and closes the window.
/// </summary>
public partial class SlipPreviewWindow : Window
{
    private readonly SlipPreviewViewModel _viewModel;
    private readonly Func<SlipPreviewViewModel, Task<string?>> _print;

    public SlipPreviewWindow(SlipPreviewViewModel viewModel, Func<SlipPreviewViewModel, Task<string?>> print)
    {
        InitializeComponent();
        DataContext = _viewModel = viewModel;
        _print = print;

        var area = SystemParameters.WorkArea;
        MaxWidth = area.Width;
        MaxHeight = area.Height;
        Width = Math.Min(900, area.Width * 0.9);
        Height = Math.Min(820, area.Height * 0.9);
    }

    /// <summary>True once the slip was sent to the printer.</summary>
    public bool Printed { get; private set; }

    private async void OnPrint(object sender, RoutedEventArgs e)
    {
        PrintButton.IsEnabled = false;
        try
        {
            var error = await _print(_viewModel).ConfigureAwait(true);
            if (error is null)
            {
                Printed = true;
                Close();
            }
            else
            {
                _viewModel.ShowError(error);
            }
        }
        finally
        {
            PrintButton.IsEnabled = true;
        }
    }

    private async void OnSavePdf(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog
        {
            FileName = _viewModel.SuggestedFileName,
            DefaultExt = ".pdf",
            Filter = "PDF document (*.pdf)|*.pdf",
            AddExtension = true,
        };

        if (dialog.ShowDialog(this) == true)
        {
            await _viewModel.SavePdfAsync(dialog.FileName).ConfigureAwait(true);
        }
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();
}
