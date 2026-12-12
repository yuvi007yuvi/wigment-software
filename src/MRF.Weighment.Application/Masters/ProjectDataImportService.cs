using System.Globalization;
using MRF.Weighment.Application.Common;
using MRF.Weighment.Domain.Common;

namespace MRF.Weighment.Application.Masters;

public enum ImportKind
{
    Vehicles = 0,
    WasteTypes = 1,
    Sources = 2,
    Destinations = 3,
    VehicleTypes = 4,
}

public sealed record ImportResult(ImportKind Kind, int Added, int Skipped, int Failed, IReadOnlyList<string> Messages)
{
    public string Summary => string.Create(CultureInfo.CurrentCulture, $"{Added} added, {Skipped} already existed, {Failed} failed.");
}

/// <summary>
/// Loads a project's common data (vehicles, waste types, locations, destinations) from a
/// spreadsheet into the masters, so it is typed once per project rather than at every PC. Each row
/// goes through the normal master services, so permissions, validation, audit and cloud sync are the
/// same as typing it by hand. Rows that already exist (same number or code) are skipped, so a
/// file can be imported again safely. Columns are matched by heading, in any order.
/// </summary>
public sealed class ProjectDataImportService
{
    private const int MaxRows = 5_000;

    private readonly FleetService _fleet;
    private readonly MasterDataService _materials;

    public ProjectDataImportService(FleetService fleet, MasterDataService materials)
    {
        _fleet = fleet;
        _materials = materials;
    }

    /// <summary>Heading row and an example row for the given kind, ready to save as CSV.</summary>
    public static IReadOnlyList<IReadOnlyList<string>> Template(ImportKind kind) => kind switch
    {
        ImportKind.Vehicles => [["Vehicle No", "Vehicle Type", "Driver", "Mobile", "Owner", "Tare (kg)"], ["UP85AB1234", "Tipper", "Ramesh", "9000011111", "ABC Transport", "9870"]],
        ImportKind.WasteTypes => [["Code", "Waste Type", "Category"], ["WET", "Wet waste", "Organic"]],
        ImportKind.Sources => [["Code", "Name", "Location"], ["W12", "Ward 12", "North zone"]],
        ImportKind.Destinations => [["Code", "Name", "Location", "Default"], ["MRF1", "MRF line 1", "Mathura", "Yes"]],
        ImportKind.VehicleTypes => [["Code", "Vehicle Type", "Default Tare (kg)"], ["TIPPER", "Tipper", "6500"]],
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    public async Task<ImportResult> ImportAsync(ImportKind kind, IReadOnlyList<string[]> rows, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(rows);
        var table = new Table(rows);
        if (table.RowCount > MaxRows)
        {
            throw new DomainException("import.too_large", $"The file has more than {MaxRows} rows. Split it into smaller files.");
        }

        var run = new Run(kind);
        switch (kind)
        {
            case ImportKind.Vehicles:
                await ImportVehiclesAsync(table, run, cancellationToken).ConfigureAwait(false);
                break;
            case ImportKind.WasteTypes:
                await ImportWasteTypesAsync(table, run, cancellationToken).ConfigureAwait(false);
                break;
            case ImportKind.Sources:
                await ImportSourcesAsync(table, run, cancellationToken).ConfigureAwait(false);
                break;
            case ImportKind.Destinations:
                await ImportDestinationsAsync(table, run, cancellationToken).ConfigureAwait(false);
                break;
            case ImportKind.VehicleTypes:
                await ImportVehicleTypesAsync(table, run, cancellationToken).ConfigureAwait(false);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(kind));
        }

        return run.ToResult();
    }

    // ---------------- per kind ----------------
    private async Task ImportVehiclesAsync(Table t, Run run, CancellationToken ct)
    {
        var number = t.Require("number", "vehicleno", "vehiclenumber", "vehicle", "regno", "registration", "registrationno");
        var type = t.Optional("type", "vehicletype");
        var driver = t.Optional("driver", "drivername");
        var mobile = t.Optional("mobile", "drivermobile", "phone", "mobileno");
        var owner = t.Optional("owner", "ownername");
        var tare = t.Optional("tare", "tarekg", "tareweight", "storedtare");

        var types = (await _fleet.ListVehicleTypesAsync(false, ct).ConfigureAwait(false)).ToList();
        var existing = (await _fleet.ListVehiclesAsync(false, ct).ConfigureAwait(false)).Select(v => v.Number).ToHashSet(StringComparer.Ordinal);
        var usedTypeCodes = types.Select(x => x.Code).ToHashSet(StringComparer.Ordinal);

        foreach (var row in t.Rows)
        {
            var raw = row.Get(number);
            if (raw.Length == 0)
            {
                continue;
            }

            try
            {
                // "UP81AG1658 (CH-5625)": the plate is the registration number, the bracketed fleet code is kept as a note.
                var (plate, fleetCode) = SplitFleetCode(raw);
                var normalized = Domain.Weighing.VehicleNumber.Parse(plate).Value;
                if (existing.Contains(normalized))
                {
                    run.Skipped++;
                    continue;
                }

                var typeName = row.Get(type);
                var vehicleType = await ResolveTypeAsync(types, usedTypeCodes, typeName.Length == 0 ? "General" : typeName, ct).ConfigureAwait(false);
                var tareKg = ParseKg(row.Get(tare));
                await _fleet.SaveVehicleAsync(null, 0, new VehicleInput(plate, vehicleType.Id, NullIfBlank(row.Get(driver)), NullIfBlank(row.Get(mobile)), NullIfBlank(row.Get(owner)) ?? fleetCode, tareKg), ct).ConfigureAwait(false);
                existing.Add(normalized);
                run.Added++;
            }
            catch (DomainException ex)
            {
                run.Fail(row.Line, ex.Message);
            }
        }
    }

    /// <summary>Splits "UP81AG1658 (CH-5625)" into the plate and the bracketed code; a number without brackets is returned as is.</summary>
    internal static (string Plate, string? FleetCode) SplitFleetCode(string raw)
    {
        var open = raw.IndexOf('(', StringComparison.Ordinal);
        var close = raw.LastIndexOf(')');
        if (open > 0 && close > open)
        {
            var plate = raw[..open].Trim();
            var code = raw[(open + 1)..close].Trim();
            if (plate.Length > 0)
            {
                return (plate, code.Length == 0 ? null : code);
            }
        }

        return (raw, null);
    }

    private async Task ImportWasteTypesAsync(Table t, Run run, CancellationToken ct)
    {
        var code = t.Optional("code", "wastecode", "materialcode");
        var name = t.Require("wastetype", "waste", "name", "material", "materialname", "wastename");
        var category = t.Optional("category", "group", "type");

        var codes = (await _materials.ListMaterialsAsync(ct).ConfigureAwait(false)).Select(m => m.Code).ToHashSet(StringComparer.Ordinal);
        var names = (await _materials.ListMaterialsAsync(ct).ConfigureAwait(false)).Select(m => m.Name.ToUpperInvariant()).ToHashSet(StringComparer.Ordinal);

        foreach (var row in t.Rows)
        {
            var materialName = row.Get(name);
            if (materialName.Length == 0)
            {
                continue;
            }

            try
            {
                var wanted = row.Get(code).ToUpperInvariant();
                if ((wanted.Length > 0 && codes.Contains(wanted)) || names.Contains(materialName.ToUpperInvariant()))
                {
                    run.Skipped++;
                    continue;
                }

                var finalCode = wanted.Length > 0 ? wanted : UniqueCode(materialName, codes);
                await _materials.CreateMaterialAsync(new MaterialInput(finalCode, materialName, NullIfBlank(row.Get(category)), []), ct).ConfigureAwait(false);
                codes.Add(finalCode.ToUpperInvariant());
                names.Add(materialName.ToUpperInvariant());
                run.Added++;
            }
            catch (DomainException ex)
            {
                run.Fail(row.Line, ex.Message);
            }
        }
    }

    private async Task ImportSourcesAsync(Table t, Run run, CancellationToken ct)
    {
        var code = t.Optional("code", "sourcecode", "locationcode");
        var name = t.Require("name", "source", "sourcename", "location", "ward", "area");
        var location = t.Optional("location", "address", "zone", "area");

        var all = await _fleet.ListSourcesAsync(false, ct).ConfigureAwait(false);
        var codes = all.Select(s => s.Code).ToHashSet(StringComparer.Ordinal);
        var names = all.Select(s => s.Name.ToUpperInvariant()).ToHashSet(StringComparer.Ordinal);

        foreach (var row in t.Rows)
        {
            var sourceName = row.Get(name);
            if (sourceName.Length == 0)
            {
                continue;
            }

            try
            {
                var wanted = row.Get(code).ToUpperInvariant();
                if ((wanted.Length > 0 && codes.Contains(wanted)) || names.Contains(sourceName.ToUpperInvariant()))
                {
                    run.Skipped++;
                    continue;
                }

                var finalCode = wanted.Length > 0 ? wanted : UniqueCode(sourceName, codes);
                var place = location == name ? null : NullIfBlank(row.Get(location));
                await _fleet.SaveSourceAsync(null, 0, finalCode, sourceName, place, ct).ConfigureAwait(false);
                codes.Add(finalCode.ToUpperInvariant());
                names.Add(sourceName.ToUpperInvariant());
                run.Added++;
            }
            catch (DomainException ex)
            {
                run.Fail(row.Line, ex.Message);
            }
        }
    }

    private async Task ImportDestinationsAsync(Table t, Run run, CancellationToken ct)
    {
        var code = t.Optional("code", "destinationcode");
        var name = t.Require("name", "destination", "destinationname", "plant", "line");
        var location = t.Optional("location", "address");
        var isDefault = t.Optional("default", "isdefault", "primary");

        var all = await _fleet.ListDestinationsAsync(false, ct).ConfigureAwait(false);
        var codes = all.Select(d => d.Code).ToHashSet(StringComparer.Ordinal);
        var names = all.Select(d => d.Name.ToUpperInvariant()).ToHashSet(StringComparer.Ordinal);
        var hasDefault = all.Any(d => d.IsDefault);

        foreach (var row in t.Rows)
        {
            var destinationName = row.Get(name);
            if (destinationName.Length == 0)
            {
                continue;
            }

            try
            {
                var wanted = row.Get(code).ToUpperInvariant();
                if ((wanted.Length > 0 && codes.Contains(wanted)) || names.Contains(destinationName.ToUpperInvariant()))
                {
                    run.Skipped++;
                    continue;
                }

                var finalCode = wanted.Length > 0 ? wanted : UniqueCode(destinationName, codes);
                // Never silently replace the current default: only the first imported default is honoured when none exists.
                var makeDefault = !hasDefault && IsYes(row.Get(isDefault));
                var place = location == name ? null : NullIfBlank(row.Get(location));
                await _fleet.SaveDestinationAsync(null, 0, finalCode, destinationName, place, makeDefault, ct).ConfigureAwait(false);
                hasDefault |= makeDefault;
                codes.Add(finalCode.ToUpperInvariant());
                names.Add(destinationName.ToUpperInvariant());
                run.Added++;
            }
            catch (DomainException ex)
            {
                run.Fail(row.Line, ex.Message);
            }
        }
    }

    private async Task ImportVehicleTypesAsync(Table t, Run run, CancellationToken ct)
    {
        var code = t.Optional("code", "typecode");
        var name = t.Require("vehicletype", "type", "name", "typename");
        var tare = t.Optional("defaulttare", "defaulttarekg", "tare", "tarekg");

        var all = (await _fleet.ListVehicleTypesAsync(false, ct).ConfigureAwait(false)).ToList();
        var codes = all.Select(x => x.Code).ToHashSet(StringComparer.Ordinal);
        var names = all.Select(x => x.Name.ToUpperInvariant()).ToHashSet(StringComparer.Ordinal);

        foreach (var row in t.Rows)
        {
            var typeName = row.Get(name);
            if (typeName.Length == 0)
            {
                continue;
            }

            try
            {
                var wanted = row.Get(code).ToUpperInvariant();
                if ((wanted.Length > 0 && codes.Contains(wanted)) || names.Contains(typeName.ToUpperInvariant()))
                {
                    run.Skipped++;
                    continue;
                }

                var finalCode = wanted.Length > 0 ? wanted : UniqueCode(typeName, codes);
                await _fleet.SaveVehicleTypeAsync(null, 0, finalCode, typeName, ParseKg(row.Get(tare)), ct).ConfigureAwait(false);
                codes.Add(finalCode.ToUpperInvariant());
                names.Add(typeName.ToUpperInvariant());
                run.Added++;
            }
            catch (DomainException ex)
            {
                run.Fail(row.Line, ex.Message);
            }
        }
    }

    // ---------------- helpers ----------------
    private async Task<VehicleTypeSummary> ResolveTypeAsync(List<VehicleTypeSummary> types, HashSet<string> usedCodes, string nameOrCode, CancellationToken ct)
    {
        var match = types.FirstOrDefault(x => string.Equals(x.Name, nameOrCode, StringComparison.OrdinalIgnoreCase)
            || string.Equals(x.Code, nameOrCode, StringComparison.OrdinalIgnoreCase));
        if (match is not null)
        {
            return match;
        }

        var created = await _fleet.SaveVehicleTypeAsync(null, 0, UniqueCode(nameOrCode, usedCodes), nameOrCode, null, ct).ConfigureAwait(false);
        types.Add(created);
        usedCodes.Add(created.Code);
        return created;
    }

    private static string UniqueCode(string name, HashSet<string> taken)
    {
        var baseCode = CodeSuggester.FromName(name, Domain.Masters.MasterRecord.CodeMaxLength - 3, allowDashes: true);
        if (baseCode.Length == 0)
        {
            baseCode = "ITEM";
        }

        var code = baseCode;
        for (var n = 2; taken.Contains(code); n++)
        {
            code = baseCode + n.ToString(CultureInfo.InvariantCulture);
        }

        return code;
    }

    private static decimal? ParseKg(string text)
    {
        if (text.Length == 0)
        {
            return null;
        }

        if (decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out var kg) && kg >= 0)
        {
            return kg;
        }

        throw new DomainException("import.weight_invalid", $"'{text}' is not a valid weight in kg.");
    }

    private static bool IsYes(string text) => text.ToUpperInvariant() is "Y" or "YES" or "TRUE" or "1" or "X";

    private static string? NullIfBlank(string text) => text.Length == 0 ? null : text;

    private sealed class Run(ImportKind kind)
    {
        private const int MaxMessages = 50;
        private readonly List<string> _messages = [];

        public int Added { get; set; }

        public int Skipped { get; set; }

        public int Failed { get; private set; }

        public void Fail(int line, string message)
        {
            Failed++;
            if (_messages.Count < MaxMessages)
            {
                _messages.Add(string.Create(CultureInfo.InvariantCulture, $"Row {line}: {message}"));
            }
        }

        public ImportResult ToResult() => new(kind, Added, Skipped, Failed, _messages);
    }

    /// <summary>A header row plus data rows. The header is the first row with any text; headings are matched ignoring case, spaces and punctuation.</summary>
    private sealed class Table
    {
        private readonly List<string> _headers = [];

        public Table(IReadOnlyList<string[]> rows)
        {
            var headerIndex = -1;
            for (var i = 0; i < rows.Count; i++)
            {
                if (rows[i].Any(c => !string.IsNullOrWhiteSpace(c)))
                {
                    headerIndex = i;
                    break;
                }
            }

            if (headerIndex < 0)
            {
                throw new DomainException("import.empty", "The file is empty.");
            }

            _headers.AddRange(rows[headerIndex].Select(Key));
            Rows = rows.Skip(headerIndex + 1)
                .Select((cells, i) => new DataRow(headerIndex + 2 + i, cells))
                .Where(r => r.Cells.Any(c => !string.IsNullOrWhiteSpace(c)))
                .ToList();
        }

        public List<DataRow> Rows { get; }

        public int RowCount => Rows.Count;

        /// <summary>Column index of the first heading matching any alias (aliases are tried in order of preference).</summary>
        public int Require(params string[] aliases) =>
            Optional(aliases) is var i && i >= 0
                ? i
                : throw new DomainException("import.column_missing", $"The file needs a column headed '{aliases[0]}' (or similar). Found: {string.Join(", ", _headers.Where(h => h.Length > 0))}.");

        public int Optional(params string[] aliases)
        {
            foreach (var alias in aliases)
            {
                var index = _headers.IndexOf(alias);
                if (index >= 0)
                {
                    return index;
                }
            }

            return -1;
        }

        private static string Key(string? heading) =>
            new([.. (heading ?? string.Empty).Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant)]);
    }

    private sealed record DataRow(int Line, string[] Cells)
    {
        public string Get(int column) => column >= 0 && column < Cells.Length ? Cells[column].Trim() : string.Empty;
    }
}
