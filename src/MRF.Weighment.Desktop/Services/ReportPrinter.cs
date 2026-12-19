using System.IO;
using System.Printing;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Markup;
using System.Windows.Media.Imaging;
using Serilog;

namespace MRF.Weighment.Desktop.Services;

/// <summary>What happened when a report was sent to the printer: an error to show, or a note for the screen.</summary>
public sealed record ReportPrintResult(string? Error, string? Note);

/// <summary>
/// Prints a report straight to the Windows default printer, the same way slips are printed: the report is
/// rendered to page images (QuestPDF) and sent as a document through <see cref="PrintDialog"/>, with no
/// print dialog. A long report asks for confirmation first so a wrong filter does not waste a stack of paper.
/// </summary>
public sealed class ReportPrinter
{
    /// <summary>Reports with more pages than this ask "print it?" first.</summary>
    public const int ConfirmAbovePages = 20;

    private bool _printing;

    /// <summary>Sends the report pages to the default printer. Call on the UI thread (it may ask for confirmation).</summary>
    public ReportPrintResult Print(IReadOnlyList<byte[]> pagePngs, string documentName)
    {
        ArgumentNullException.ThrowIfNull(pagePngs);
        if (pagePngs.Count == 0)
        {
            return new ReportPrintResult("There is nothing to print.", null);
        }

        if (_printing)
        {
            return new ReportPrintResult("A print is already in progress. Please wait.", null);
        }

        _printing = true;
        try
        {
            return SendToPrinter(pagePngs, documentName);
        }
        finally
        {
            _printing = false;
        }
    }

    private static ReportPrintResult SendToPrinter(IReadOnlyList<byte[]> pagePngs, string documentName)
    {
        PrintQueue queue;
        try
        {
            queue = LocalPrintServer.GetDefaultPrintQueue();
        }
#pragma warning disable CA1031 // No default printer / spooler problems must be reported, not crash the app.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            Log.Error(ex, "No default printer");
            return new ReportPrintResult("No default printer is set. Set the report printer as the Windows default printer and try again.", null);
        }

        if (pagePngs.Count > ConfirmAbovePages)
        {
            var answer = System.Windows.MessageBox.Show(
                System.Windows.Application.Current?.MainWindow,
                $"This report is {pagePngs.Count} pages long. Print it on {queue.FullName}?",
                "Print report",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);
            if (answer != MessageBoxResult.Yes)
            {
                return new ReportPrintResult(null, "Printing cancelled.");
            }
        }

        try
        {
            Log.Information("Printing report ({Pages} page(s)) to {Printer}", pagePngs.Count, queue.FullName);
            var dialog = new PrintDialog { PrintQueue = queue };
            dialog.PrintTicket.PageOrientation = PageOrientation.Landscape;
            var document = BuildDocument(pagePngs, dialog.PrintableAreaWidth, dialog.PrintableAreaHeight);
            dialog.PrintDocument(document.DocumentPaginator, documentName);
            return new ReportPrintResult(null, $"{documentName} ({pagePngs.Count} page(s)) sent to {queue.FullName}.");
        }
#pragma warning disable CA1031 // Printer/driver failures must be reported, not crash the app.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            Log.Error(ex, "Printing report failed");
            return new ReportPrintResult("Printing failed: " + ex.Message, null);
        }
    }

    /// <summary>One fixed page per rendered image, scaled to fit the printable area.</summary>
    private static FixedDocument BuildDocument(IReadOnlyList<byte[]> pagePngs, double width, double height)
    {
        var document = new FixedDocument();
        foreach (var png in pagePngs)
        {
            var bitmap = new BitmapImage();
            using (var stream = new MemoryStream(png))
            {
                bitmap.BeginInit();
                bitmap.CacheOption = BitmapCacheOption.OnLoad;
                bitmap.StreamSource = stream;
                bitmap.EndInit();
            }

            bitmap.Freeze();
            var page = new FixedPage { Width = width, Height = height };
            page.Children.Add(new System.Windows.Controls.Image { Source = bitmap, Width = width, Height = height, Stretch = System.Windows.Media.Stretch.Uniform });
            var content = new PageContent();
            ((IAddChild)content).AddChild(page);
            document.Pages.Add(content);
        }

        return document;
    }
}
