using System.Collections.ObjectModel;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.DependencyInjection;
using MRF.Weighment.Application.Common;
using MRF.Weighment.Application.Masters;

namespace MRF.Weighment.Desktop.ViewModels;

public sealed record ImportKindOption(ImportKind Kind, string Title, string Help)
{
    public override string ToString() => Title;
}

/// <summary>
/// "Project data" page: fill the masters (vehicles, waste types, locations, destinations) from an
/// Excel or CSV sheet kept for the project, instead of typing each record on every PC.
/// </summary>
public sealed partial class DataImportViewModel : ViewModelBase
{
    public DataImportViewModel(IServiceScopeFactory scopes)
        : base(scopes)
    {
        Kinds =
        [
            new(ImportKind.Vehicles, "Vehicles", "Columns: Vehicle No, Vehicle Type, Driver, Mobile, Owner, Tare (kg). Missing vehicle types are created."),
            new(ImportKind.WasteTypes, "Waste types (materials)", "Columns: Code (optional), Waste Type, Category (optional)."),
            new(ImportKind.Sources, "Locations / sources", "Columns: Code (optional), Name, Location (optional)."),
            new(ImportKind.Destinations, "Destinations", "Columns: Code (optional), Name, Location (optional), Default (Yes for the default)."),
            new(ImportKind.VehicleTypes, "Vehicle types", "Columns: Code (optional), Vehicle Type, Default Tare (kg) (optional)."),
        ];
        _selectedKind = Kinds[0];
        SlipReplace = new SlipReplaceViewModel(scopes);
        SlipReplace.Replaced += (_, _) => Changed?.Invoke(this, EventArgs.Empty);
    }

    public SlipReplaceViewModel SlipReplace { get; }

    public event EventHandler? Changed;

    public IReadOnlyList<ImportKindOption> Kinds { get; }

    public ObservableCollection<string> Messages { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Help))]
    private ImportKindOption _selectedKind;

    [ObservableProperty] private string? _lastResult;

    public string Help => SelectedKind.Help + " Rows that already exist are skipped, so the same file can be imported again.";

    public async Task ImportFileAsync(string path)
    {
        Messages.Clear();
        LastResult = null;
        ErrorMessage = null;
        IReadOnlyList<string[]> rows;
        try
        {
            await using var stream = File.OpenRead(path);
            rows = TabularFile.Read(stream, path);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or System.Xml.XmlException)
        {
            ErrorMessage = $"Could not read the file: {ex.Message}";
            return;
        }

        ImportResult? result = null;
        var kind = SelectedKind.Kind;
        var ok = await RunAsync<ProjectDataImportService>(async s => result = await s.ImportAsync(kind, rows).ConfigureAwait(true)).ConfigureAwait(true);
        if (ok && result is not null)
        {
            LastResult = $"{SelectedKind.Title}: {result.Summary}";
            foreach (var message in result.Messages)
            {
                Messages.Add(message);
            }

            if (result.Added > 0)
            {
                Changed?.Invoke(this, EventArgs.Empty);
            }
        }
    }

    public bool TrySaveTemplate(string path)
    {
        ErrorMessage = null;
        try
        {
            File.WriteAllText(path, TabularFile.WriteCsv(ProjectDataImportService.Template(SelectedKind.Kind)), new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
            LastResult = $"Template saved to {path}. Fill it in Excel and import it here.";
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ErrorMessage = $"Could not save the template: {ex.Message}";
            return false;
        }
    }
}
