using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.DependencyInjection;
using MRF.Weighment.Application.Common;
using MRF.Weighment.Application.Weighing;

namespace MRF.Weighment.Desktop.ViewModels;

/// <summary>Replaces the slips of chosen days with a weighbridge sheet: preview first, then one confirmation.</summary>
public sealed partial class SlipReplaceViewModel : ViewModelBase
{
    private IReadOnlyList<string[]>? _rows;
    private SlipImportRequest? _request;
    private SlipImportPreview? _preview;

    public SlipReplaceViewModel(IServiceScopeFactory scopes)
        : base(scopes)
    {
    }

    public event EventHandler? Replaced;

    [ObservableProperty] private bool _isAllowed;

    [ObservableProperty] private DateTime? _fromDate;

    [ObservableProperty] private DateTime? _toDate;

    [ObservableProperty] private string? _firstNumber;

    [ObservableProperty] private bool _renumberLater;

    [ObservableProperty] private string? _summary;

    [ObservableProperty] private bool _canReplace;

    // A preview only stands for the choices it was made with.
    partial void OnFromDateChanged(DateTime? value) => Forget();

    partial void OnToDateChanged(DateTime? value) => Forget();

    partial void OnFirstNumberChanged(string? value) => Forget();

    partial void OnRenumberLaterChanged(bool value) => Forget();

    public async Task PreviewAsync(string path)
    {
        Forget();
        ErrorMessage = null;
        if (FromDate is not { } from || ToDate is not { } to)
        {
            ErrorMessage = "Choose the first and last day.";
            return;
        }

        long? first = null;
        if (!string.IsNullOrWhiteSpace(FirstNumber))
        {
            if (!long.TryParse(FirstNumber.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var typed))
            {
                ErrorMessage = "The first slip number must be a whole number.";
                return;
            }

            first = typed;
        }

        try
        {
            await using var stream = File.OpenRead(path);
            _rows = TabularFile.Read(stream, path);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or System.Xml.XmlException)
        {
            ErrorMessage = $"Could not read the file: {ex.Message}";
            return;
        }

        var request = new SlipImportRequest(DateOnly.FromDateTime(from), DateOnly.FromDateTime(to), first, RenumberLater);
        SlipImportPreview? preview = null;
        var rows = _rows;
        if (await RunAsync<SlipImportService>(async s => preview = await s.PreviewAsync(rows, request).ConfigureAwait(true)).ConfigureAwait(true)
            && preview is not null)
        {
            _request = request;
            _preview = preview;
            Summary = Describe(preview);
            CanReplace = true;
        }
    }

    public async Task ReplaceAsync()
    {
        if (_rows is not { } rows || _request is not { } request || _preview is not { } preview)
        {
            return;
        }

        if (MessageBox.Show(
                Describe(preview) + "\n\nReplace these slips now? A copy of the data is saved first.",
                "Replace slips",
                MessageBoxButton.OKCancel,
                MessageBoxImage.Warning,
                MessageBoxResult.Cancel) != MessageBoxResult.OK)
        {
            return;
        }

        var folder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            "MRF slip import",
            DateTime.Now.ToString("yyyy-MM-dd HH-mm-ss", CultureInfo.InvariantCulture));
        CanReplace = false;
        SlipImportPreview? done = null;
        var ok = await RunAsync<SlipImportService>(async s =>
        {
            try
            {
                // Without the safety copy nothing is removed.
                Directory.CreateDirectory(folder);
                await s.SaveDatabaseCopyAsync(Path.Combine(folder, "database-before.db")).ConfigureAwait(true);
                var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true);
                await File.WriteAllTextAsync(Path.Combine(folder, "removed-slips.csv"), preview.BackupCsv, utf8).ConfigureAwait(true);
                if (preview.CloudCleanupSql.Length > 0)
                {
                    await File.WriteAllTextAsync(Path.Combine(folder, "cloud-cleanup.sql"), preview.CloudCleanupSql, new UTF8Encoding(false)).ConfigureAwait(true);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new Domain.Common.DomainException("import.copy_failed", $"Could not save the safety copy, so nothing was changed: {ex.Message}");
            }

            done = await s.ImportAsync(rows, request).ConfigureAwait(true);
        }).ConfigureAwait(true);

        if (ok && done is not null)
        {
            _preview = null;
            Summary = string.Create(
                CultureInfo.CurrentCulture,
                $"Done: removed {done.Removed}, added {done.Added} (slip {done.FirstNumber} to {done.LastNumber}).\nSafety copy and the cloud clean-up script are in:\n{folder}");
            Replaced?.Invoke(this, EventArgs.Empty);
        }
    }

    private void Forget()
    {
        _preview = null;
        _request = null;
        CanReplace = false;
        Summary = null;
    }

    private static string Describe(SlipImportPreview p)
    {
        var text = new StringBuilder();
        foreach (var day in p.Days)
        {
            text.AppendLine(CultureInfo.CurrentCulture, $"{day.Date:dd/MM/yyyy}: remove {day.Removed} ({day.RemovedNetKg:N0} kg), add {day.Added} ({day.AddedNetKg:N0} kg)");
        }

        text.Append(CultureInfo.CurrentCulture, $"New slip numbers: {p.FirstNumber} to {p.LastNumber}");
        if (p.OpenSlipsRemoved > 0)
        {
            text.Append(CultureInfo.CurrentCulture, $"\nIncluding {p.OpenSlipsRemoved} open slip(s) still waiting for the second weight.");
        }

        if (p.LaterSlipsRenumbered > 0)
        {
            text.Append(CultureInfo.CurrentCulture, $"\n{p.LaterSlipsRenumbered} later slip(s) get new numbers. Their printed slips will no longer match.");
        }

        if (p.NewMasters.Count > 0)
        {
            text.Append(CultureInfo.CurrentCulture, $"\n{p.NewMasters.Count} new vehicle/supplier/waste type record(s) will be created.");
        }

        return text.ToString();
    }
}
