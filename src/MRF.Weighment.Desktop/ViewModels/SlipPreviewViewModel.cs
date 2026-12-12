using System.Collections.ObjectModel;
using System.IO;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.DependencyInjection;
using MRF.Weighment.Application.Printing;
using MRF.Weighment.Domain.Slips;
using MRF.Weighment.Printing;

namespace MRF.Weighment.Desktop.ViewModels;

/// <summary>
/// Slip preview. The preview images, printed pages and PDF all come from the same rendered
/// document. Every print/export is recorded BEFORE output, so the next one is a duplicate even
/// if the printer then fails (the conservative direction for a weighment slip).
/// </summary>
public sealed partial class SlipPreviewViewModel : ViewModelBase
{
    private const int PreviewDpi = 110;

    private readonly SlipRenderer _renderer;
    private Guid _weighmentId;

    public SlipPreviewViewModel(IServiceScopeFactory scopes, SlipRenderer renderer)
        : base(scopes)
    {
        _renderer = renderer;
    }

    public ObservableCollection<BitmapImage> Pages { get; } = [];

    public SlipData? Slip { get; private set; }

    public Guid WeighmentId => _weighmentId;

    [ObservableProperty] private string _title = "Slip preview";
    [ObservableProperty] private string _printStatus = string.Empty;
    [ObservableProperty] private string? _lastResult;
    [ObservableProperty] private bool _isReady;

    public async Task<bool> LoadAsync(Guid weighmentId)
    {
        _weighmentId = weighmentId;
        IsReady = false;
        SlipData? slip = null;
        if (!await RunAsync<SlipService>(async s => slip = await s.PrepareAsync(weighmentId).ConfigureAwait(true)).ConfigureAwait(true))
        {
            return false;
        }

        Slip = slip!;
        Title = $"Slip {Slip.SlipNumber}";
        PrintStatus = Slip.Watermark is null
            ? "Original – this is the first print of this slip."
            : $"{Slip.Watermark} – print #{Slip.PrintNumber}. Previous prints of this slip are on record.";

        Pages.Clear();
        foreach (var png in _renderer.RenderImages(Slip, PreviewDpi))
        {
            Pages.Add(ToBitmap(png));
        }

        IsReady = true;
        return true;
    }

    /// <summary>Page images at printer resolution for the current slip.</summary>
    public IReadOnlyList<BitmapImage> RenderForPrinter() =>
        Slip is null ? [] : _renderer.RenderImages(Slip, SlipRenderer.PrintDpiFor(Slip.Template.Layout)).Select(ToBitmap).ToList();

    /// <summary>Page images (PNG) at printer resolution, for printing straight through GDI.</summary>
    public IReadOnlyList<byte[]> RenderPngForPrinter() =>
        Slip is null ? [] : _renderer.RenderImages(Slip, SlipRenderer.PrintDpiFor(Slip.Template.Layout)).ToList();

    public bool IsThermal => Slip is not null && SlipRenderer.IsThermal(Slip.Template.Layout);

    /// <summary>Slips whose page height follows the content (roll or Aligarh continuous form).</summary>
    public bool IsContinuous => Slip is not null && (IsThermal || Slip.Template.Layout == MRF.Weighment.ClientConfiguration.SlipLayout.Aligarh);

    public string SuggestedFileName => Slip is null ? "slip.pdf" : string.Concat(Slip.SlipNumber.Split(Path.GetInvalidFileNameChars())) + ".pdf";

    /// <summary>Records the print. Returns false (with the reason shown) if it may not be printed now.</summary>
    public Task<bool> RecordAsync(SlipOutput output, string? printerName) =>
        Slip is null
            ? Task.FromResult(false)
            : RunAsync<SlipService>(s => s.RecordPrintAsync(_weighmentId, Slip.PrintNumber, output, printerName));

    public async Task<bool> SavePdfAsync(string path)
    {
        if (Slip is null || !await RecordAsync(SlipOutput.Pdf, null).ConfigureAwait(true))
        {
            return false;
        }

        var pdf = _renderer.RenderPdf(Slip);
        await File.WriteAllBytesAsync(path, pdf).ConfigureAwait(true);
        await AfterOutputAsync($"Saved {Path.GetFileName(path)}.").ConfigureAwait(true);
        return true;
    }

    /// <summary>Reloads the slip (a failed print is still recorded, so the next print is a duplicate).</summary>
    public Task<bool> ReloadAsync() => LoadAsync(_weighmentId);

    /// <summary>Shows an error from the print step in the preview window.</summary>
    public void ShowError(string message) => ErrorMessage = message;

    public Task AfterOutputAsync(string message)
    {
        // Reload: any further output from this window is now a duplicate.
        LastResult = message;
        return ReloadKeepingMessageAsync(message);
    }

    private async Task ReloadKeepingMessageAsync(string message)
    {
        await LoadAsync(_weighmentId).ConfigureAwait(true);
        LastResult = message;
    }

    private static BitmapImage ToBitmap(byte[] png)
    {
        var image = new BitmapImage();
        using var stream = new MemoryStream(png);
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.StreamSource = stream;
        image.EndInit();
        image.Freeze();
        return image;
    }
}
