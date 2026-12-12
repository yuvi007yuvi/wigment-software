using System.Printing;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Markup;
using Microsoft.Extensions.DependencyInjection;
using MRF.Weighment.Desktop.ViewModels;
using MRF.Weighment.Desktop.Views;
using MRF.Weighment.Domain.Slips;
using Serilog;

namespace MRF.Weighment.Desktop.Services;

/// <summary>
/// Prints the slip for a weighment straight to the Windows default printer: no preview window
/// and no print dialog. Every print is recorded BEFORE output, so the next one is a duplicate
/// even if the printer then fails (the conservative direction for a weighment slip).
/// </summary>
public sealed class SlipPreviewLauncher
{
    private readonly IServiceProvider _services;

    public SlipPreviewLauncher(IServiceProvider services)
    {
        _services = services;
    }

    /// <summary>
    /// Opens the slip preview (sized to fit the screen). Returns an error message if the slip cannot be shown,
    /// otherwise null; <see cref="LastSentMessage"/> is set when the slip was printed from the preview.
    /// </summary>
    public async Task<string?> ShowAsync(Guid weighmentId)
    {
        LastSentMessage = null;
        var viewModel = _services.GetRequiredService<SlipPreviewViewModel>();
        if (!await viewModel.LoadAsync(weighmentId).ConfigureAwait(true))
        {
            return viewModel.ErrorMessage;
        }

        var window = new SlipPreviewWindow(viewModel, PrintAsync) { Owner = System.Windows.Application.Current.MainWindow };
        window.ShowDialog();
        return null;
    }

    /// <summary>Text for the screen after a slip was sent to the printer.</summary>
    public string? LastSentMessage { get; private set; }

    /// <summary>How long the same slip cannot be printed again after it was sent (stops button spamming).</summary>
    private static readonly TimeSpan ReprintCooldown = TimeSpan.FromSeconds(10);

    private readonly Dictionary<Guid, DateTime> _lastPrinted = [];
    private bool _printing;

    /// <summary>One print at a time, and the same slip not again within <see cref="ReprintCooldown"/>.</summary>
    private async Task<string?> PrintAsync(SlipPreviewViewModel viewModel)
    {
        if (_printing)
        {
            return "A print is already in progress. Please wait.";
        }

        if (_lastPrinted.TryGetValue(viewModel.WeighmentId, out var last) && DateTime.UtcNow - last < ReprintCooldown)
        {
            var wait = (int)Math.Ceiling((ReprintCooldown - (DateTime.UtcNow - last)).TotalSeconds);
            return $"This slip was just printed. Wait {wait} second(s) before printing it again.";
        }

        _printing = true;
        try
        {
            var error = await SendToPrinterAsync(viewModel).ConfigureAwait(true);
            _lastPrinted[viewModel.WeighmentId] = DateTime.UtcNow;
            return error;
        }
        finally
        {
            _printing = false;
        }
    }

    /// <summary>Records the print and sends the slip straight to the default printer. Returns an error message, or null.</summary>
    private async Task<string?> SendToPrinterAsync(SlipPreviewViewModel viewModel)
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
            return "No default printer is set. Set the slip printer as the Windows default printer and try again.";
        }

        if (!await viewModel.RecordAsync(SlipOutput.Printer, queue.FullName).ConfigureAwait(true))
        {
            return viewModel.ErrorMessage;
        }

        try
        {
            Log.Information("Printing {Slip} to {Printer} (continuous: {Continuous})", viewModel.Title, queue.FullName, viewModel.IsContinuous);
            var sent = false;
            if (viewModel.IsContinuous)
            {
                try
                {
                    PrintContinuous(queue.FullName, viewModel.Title, viewModel.RenderPngForPrinter());
                    sent = true;
                }
#pragma warning disable CA1031 // The custom-size path failed: fall back to the standard path rather than print nothing.
                catch (Exception ex)
#pragma warning restore CA1031
                {
                    Log.Warning(ex, "Continuous slip print failed; trying the standard print path");
                }
            }

            if (!sent)
            {
                var dialog = new PrintDialog { PrintQueue = queue };
                var document = BuildDocument(dialog, viewModel.RenderForPrinter(), viewModel.IsContinuous);
                dialog.PrintDocument(document.DocumentPaginator, viewModel.Title);
            }

            LastSentMessage = $"{viewModel.Title} sent to {queue.FullName}.";
            return null;
        }
#pragma warning disable CA1031 // Printer/driver failures must be reported, not crash the app.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            Log.Error(ex, "Printing slip failed");
            await viewModel.ReloadAsync().ConfigureAwait(true);
            return "Printing failed: " + ex.Message + " The print was recorded; the next print is a duplicate.";
        }
    }

    /// <summary>
    /// Continuous slips (Aligarh, thermal) go through GDI with a custom paper size exactly as tall as the
    /// slip, set on every print. Dot-matrix drivers feed by that paper height, so the paper stops right
    /// after the slip instead of feeding a whole A4/Letter page.
    /// </summary>
    private static void PrintContinuous(string printerName, string documentName, IReadOnlyList<byte[]> pngPages)
    {
        var images = pngPages.Select(png => System.Drawing.Image.FromStream(new System.IO.MemoryStream(png))).ToList();
        try
        {
            var index = 0;
            using var document = new System.Drawing.Printing.PrintDocument { DocumentName = documentName, PrinterSettings = { PrinterName = printerName } };
            document.OriginAtMargins = false;
            document.DefaultPageSettings.Margins = new System.Drawing.Printing.Margins(0, 0, 0, 0);
            var paperWidth = document.DefaultPageSettings.PaperSize.Width; // 1/100 inch, as the driver reports it

            document.QueryPageSettings += (_, e) =>
            {
                // Printable width of the driver's paper; the slip is scaled to it and the paper made as tall as the slip.
                var printable = e.PageSettings.PrintableArea;
                var drawWidth = printable.Width > 0 ? printable.Width : paperWidth;
                var image = images[index];
                var slipHeight = drawWidth * image.Height / image.Width;
                var paperHeight = (int)Math.Ceiling(slipHeight + (2 * e.PageSettings.HardMarginY) + 4);
                e.PageSettings.PaperSize = new System.Drawing.Printing.PaperSize("Slip", paperWidth, paperHeight);
                e.PageSettings.Margins = new System.Drawing.Printing.Margins(0, 0, 0, 0);
                UseBestResolution(e.PageSettings);
            };

            document.PrintPage += (_, e) =>
            {
                var image = images[index];
                var drawWidth = e.PageSettings.PrintableArea.Width > 0 ? e.PageSettings.PrintableArea.Width : paperWidth;
                var drawHeight = drawWidth * image.Height / image.Width;
                var (dotsX, dotsY) = PrinterDots(e.PageSettings);
                using var dots = ToSolidDots(image, (int)Math.Round(drawWidth / 100d * dotsX), (int)Math.Round(drawHeight / 100d * dotsY));
                var graphics = e.Graphics!;
                graphics.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.NearestNeighbor;
                graphics.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.Half;
                graphics.DrawImage(dots, new System.Drawing.RectangleF(0, 0, drawWidth, drawHeight));
                index++;
                e.HasMorePages = index < images.Count;
            };

            document.Print();
        }
        finally
        {
            foreach (var image in images)
            {
                image.Dispose();
            }
        }
    }

    /// <summary>Dots per inch the printer will use for this page (driver's choice, else 240 x 144 as on Epson 9-pin printers).</summary>
    private static (int X, int Y) PrinterDots(System.Drawing.Printing.PageSettings pageSettings)
    {
        var resolution = pageSettings.PrinterResolution;
        return resolution.X > 0 && resolution.Y > 0 ? (resolution.X, resolution.Y) : (240, 144);
    }

    /// <summary>
    /// Redraws the slip as pure black dots on white at exactly the printer's dot grid. Smooth grey text edges
    /// would be halftoned by the driver into scattered dots; solid black dots stay readable. A dot is printed
    /// when about a fifth of its area is ink, which also thickens thin strokes.
    /// </summary>
    private static System.Drawing.Bitmap ToSolidDots(System.Drawing.Image source, int width, int height)
    {
        width = Math.Max(width, 1);
        height = Math.Max(height, 1);
        using var src = new System.Drawing.Bitmap(source);
        var srcData = src.LockBits(new System.Drawing.Rectangle(0, 0, src.Width, src.Height), System.Drawing.Imaging.ImageLockMode.ReadOnly, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        var srcBytes = new byte[Math.Abs(srcData.Stride) * src.Height];
        System.Runtime.InteropServices.Marshal.Copy(srcData.Scan0, srcBytes, 0, srcBytes.Length);
        var stride = srcData.Stride;
        src.UnlockBits(srcData);

        var result = new System.Drawing.Bitmap(width, height, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
        var dstData = result.LockBits(new System.Drawing.Rectangle(0, 0, width, height), System.Drawing.Imaging.ImageLockMode.WriteOnly, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
        var dst = new byte[Math.Abs(dstData.Stride) * height];
        for (var y = 0; y < height; y++)
        {
            var y0 = (int)((long)y * src.Height / height);
            var y1 = Math.Max(y0 + 1, (int)((long)(y + 1) * src.Height / height));
            for (var x = 0; x < width; x++)
            {
                var x0 = (int)((long)x * src.Width / width);
                var x1 = Math.Max(x0 + 1, (int)((long)(x + 1) * src.Width / width));
                long ink = 0;
                var count = 0;
                for (var sy = y0; sy < y1 && sy < src.Height; sy++)
                {
                    var row = sy * stride;
                    for (var sx = x0; sx < x1 && sx < src.Width; sx++)
                    {
                        var i = row + (sx * 4);
                        var luminance = ((srcBytes[i] * 29) + (srcBytes[i + 1] * 150) + (srcBytes[i + 2] * 77)) >> 8;
                        ink += 255 - luminance;
                        count++;
                    }
                }

                var black = count > 0 && ink * 100 >= (long)count * 255 * 20;
                var o = (y * dstData.Stride) + (x * 3);
                var value = (byte)(black ? 0 : 255);
                dst[o] = value;
                dst[o + 1] = value;
                dst[o + 2] = value;
            }
        }

        System.Runtime.InteropServices.Marshal.Copy(dst, 0, dstData.Scan0, dst.Length);
        result.UnlockBits(dstData);
        return result;
    }

    /// <summary>Asks the driver for its sharpest print quality (e.g. 240 x 144 dpi on an Epson dot-matrix) so the user need not set it.</summary>
    private static void UseBestResolution(System.Drawing.Printing.PageSettings pageSettings)
    {
        try
        {
            System.Drawing.Printing.PrinterResolution? best = null;
            foreach (System.Drawing.Printing.PrinterResolution resolution in pageSettings.PrinterSettings.PrinterResolutions)
            {
                if (resolution.X > 0 && resolution.Y > 0 && (best is null || (long)resolution.X * resolution.Y > (long)best.X * best.Y))
                {
                    best = resolution;
                }
            }

            if (best is null)
            {
                foreach (System.Drawing.Printing.PrinterResolution resolution in pageSettings.PrinterSettings.PrinterResolutions)
                {
                    if (resolution.Kind == System.Drawing.Printing.PrinterResolutionKind.High)
                    {
                        best = resolution;
                    }
                }
            }

            if (best is not null)
            {
                pageSettings.PrinterResolution = best;
                Log.Information("Slip print quality set to {X}x{Y} ({Kind})", best.X, best.Y, best.Kind);
            }
        }
#pragma warning disable CA1031 // A driver that will not report or accept resolutions keeps its own setting.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            Log.Warning(ex, "Could not set the slip print quality");
        }
    }

    /// <summary>
    /// Drivers feed paper by the paper size in the print ticket, not by the XPS page height, so a
    /// slip printed on a full-page form feeds a whole page. Ask for a custom form as tall as the slip.
    /// </summary>
    private static void ApplySlipPaperSize(PrintDialog dialog, double contentWidth, double contentHeight)
    {
        try
        {
            var ticket = dialog.PrintTicket ?? dialog.PrintQueue?.UserPrintTicket;
            if (ticket is null)
            {
                return;
            }

            var paperWidth = Math.Max(ticket.PageMediaSize?.Width ?? contentWidth, contentWidth);
            var paperHeight = contentHeight + (paperWidth - contentWidth);
            ticket.PageMediaSize = new PageMediaSize(PageMediaSizeName.Unknown, paperWidth, paperHeight);
            var merged = dialog.PrintQueue?.MergeAndValidatePrintTicket(dialog.PrintQueue.UserPrintTicket, ticket);
            if (merged?.ValidatedPrintTicket is { } validated)
            {
                Log.Information("Slip paper size requested {W}x{H}, driver gave {VW}x{VH}", paperWidth, paperHeight, validated.PageMediaSize?.Width, validated.PageMediaSize?.Height);
                dialog.PrintTicket = validated;
            }
        }
#pragma warning disable CA1031 // A driver that rejects a custom size must not block printing.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            Log.Warning(ex, "Could not set custom slip paper size");
        }
    }

    /// <summary>
    /// One fixed page per rendered image. A4 fills the printable area; continuous slips are scaled
    /// to the paper width and given their natural height.
    /// </summary>
    private static FixedDocument BuildDocument(PrintDialog dialog, IReadOnlyList<System.Windows.Media.Imaging.BitmapImage> pages, bool continuous)
    {
        var width = dialog.PrintableAreaWidth;
        if (continuous && pages.Count > 0)
        {
            ApplySlipPaperSize(dialog, width, width * pages[0].PixelHeight / pages[0].PixelWidth);
        }

        var document = new FixedDocument();
        foreach (var bitmap in pages)
        {
            var height = continuous ? width * bitmap.PixelHeight / bitmap.PixelWidth : dialog.PrintableAreaHeight;
            var page = new FixedPage { Width = width, Height = height };
            page.Children.Add(new Image { Source = bitmap, Width = width, Height = height, Stretch = System.Windows.Media.Stretch.Uniform });
            var content = new PageContent();
            ((IAddChild)content).AddChild(page);
            document.Pages.Add(content);
        }

        return document;
    }
}
