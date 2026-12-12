using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Markup;
using System.Windows.Media;
using Microsoft.Win32;
using MRF.Weighment.Desktop.ViewModels;
using MRF.Weighment.Domain.Slips;
using Serilog;

namespace MRF.Weighment.Desktop.Views;

public partial class SlipPreviewWindow : Window
{
    private readonly SlipPreviewViewModel _viewModel;

    public SlipPreviewWindow(SlipPreviewViewModel viewModel)
    {
        InitializeComponent();
        DataContext = _viewModel = viewModel;
    }

    private async void OnPrint(object sender, RoutedEventArgs e)
    {
        var dialog = new PrintDialog { UserPageRangeEnabled = false };
        if (dialog.ShowDialog() != true)
        {
            return;
        }

        var printer = dialog.PrintQueue?.FullName;
        if (!await _viewModel.RecordAsync(SlipOutput.Printer, printer).ConfigureAwait(true))
        {
            return;
        }

        try
        {
            var document = BuildDocument(dialog, _viewModel.RenderForPrinter(), _viewModel.IsContinuous);
            dialog.PrintDocument(document.DocumentPaginator, Title);
            await _viewModel.AfterOutputAsync($"Sent to {printer}.").ConfigureAwait(true);
        }
#pragma warning disable CA1031 // Printer/driver failures must be reported, not crash the app.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            Log.Error(ex, "Printing slip failed");
            await _viewModel.AfterOutputAsync("Printing failed: " + ex.Message + " The print was recorded; reprint as a duplicate.").ConfigureAwait(true);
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

    /// <summary>
    /// One fixed page per rendered image. A4 fills the printable area; thermal slips are scaled
    /// to the roll width and given their natural height (continuous paper).
    /// </summary>
    private static FixedDocument BuildDocument(PrintDialog dialog, IReadOnlyList<System.Windows.Media.Imaging.BitmapImage> pages, bool thermal)
    {
        var width = dialog.PrintableAreaWidth;
        var document = new FixedDocument();
        foreach (var bitmap in pages)
        {
            var height = thermal ? width * bitmap.PixelHeight / bitmap.PixelWidth : dialog.PrintableAreaHeight;
            var page = new FixedPage { Width = width, Height = height };
            page.Children.Add(new Image { Source = bitmap, Width = width, Height = height, Stretch = Stretch.Uniform });
            var content = new PageContent();
            ((IAddChild)content).AddChild(page);
            document.Pages.Add(content);
        }

        return document;
    }
}
