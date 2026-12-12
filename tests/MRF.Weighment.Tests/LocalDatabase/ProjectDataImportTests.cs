using System.IO.Compression;
using System.Text;
using MRF.Weighment.Application.Common;
using MRF.Weighment.Application.Masters;
using MRF.Weighment.Domain.Common;

namespace MRF.Weighment.Tests.LocalDatabase;

public class ProjectDataImportTests
{
    private static IReadOnlyList<string[]> Csv(string text) => TabularFile.ParseCsv(text);

    [Fact]
    public void Csv_handles_quotes_embedded_commas_and_semicolon_exports()
    {
        var rows = Csv("Name,Location\r\n\"Ward 12, North\",\"He said \"\"hi\"\"\"\r\nWard 3,Zone\r\n");
        Assert.Equal(3, rows.Count);
        Assert.Equal("Ward 12, North", rows[1][0]);
        Assert.Equal("He said \"hi\"", rows[1][1]);

        var european = Csv("Code;Name\nA;Alpha\n");
        Assert.Equal(["A", "Alpha"], european[1]);
    }

    [Fact]
    public void Xlsx_first_sheet_is_read_with_shared_strings_and_gaps()
    {
        using var stream = BuildXlsx();
        var rows = TabularFile.Read(stream, "project.xlsx");
        Assert.Equal(["Vehicle No", "Vehicle Type", "Tare (kg)"], rows[0]);
        Assert.Equal(["UP85AB1234", "Tipper", "9870"], rows[1]);
        Assert.Equal(["UP85CD5678", "", "7000"], rows[2]); // empty middle cell
    }

    [Fact]
    public void Unsupported_files_get_a_clear_message()
    {
        using var stream = new MemoryStream();
        Assert.Throws<InvalidDataException>(() => TabularFile.Read(stream, "old.xls"));
        Assert.Throws<InvalidDataException>(() => TabularFile.Read(new MemoryStream([1, 2, 3]), "broken.xlsx"));
    }

    [Theory]
    [InlineData("Recity Network Pvt Ltd", 12, "RNPL")]
    [InlineData("Mathura MRF", 8, "MATHURAM")]
    [InlineData("Wet waste", 20, "WETWASTE")]
    [InlineData("  ", 8, "")]
    public void Codes_are_suggested_from_names(string name, int max, string expected) =>
        Assert.Equal(expected, CodeSuggester.FromName(name, max));

    [Fact]
    public async Task Vehicles_import_creates_types_skips_duplicates_and_reports_bad_rows()
    {
        await using var h = await LocalDbHarness.CreateAsync();
        await h.ProvisionAndSignInAsync();
        var rows = Csv("Vehicle No,Type,Driver,Mobile,Owner,Tare\nup 85 ab 1234,Tipper,Ramesh,9000011111,ABC,9870\nUP85CD5678,tipper,,,,\nUP-85-AB-1234,Tipper,,,,\nUP85EF0001,Compactor,,,,abc\n,,,,,\n");

        var result = await h.RunAsync<ProjectDataImportService, ImportResult>(s => s.ImportAsync(ImportKind.Vehicles, rows));

        Assert.Equal(2, result.Added);
        Assert.Equal(1, result.Skipped); // same number, different formatting
        Assert.Equal(1, result.Failed);
        Assert.Contains("Row 5", Assert.Single(result.Messages));

        var vehicles = await h.RunAsync<FleetService, IReadOnlyList<VehicleSummary>>(f => f.ListVehiclesAsync(false));
        Assert.Equal(["UP85AB1234", "UP85CD5678"], vehicles.Select(v => v.Number));
        Assert.Equal(9870m, vehicles[0].StoredTareKg);
        var types = await h.RunAsync<FleetService, IReadOnlyList<VehicleTypeSummary>>(f => f.ListVehicleTypesAsync(false));
        Assert.Single(types, t => t.Name == "Tipper"); // case-insensitive match reused, not duplicated

        // Importing the same file again changes nothing.
        var again = await h.RunAsync<ProjectDataImportService, ImportResult>(s => s.ImportAsync(ImportKind.Vehicles, rows));
        Assert.Equal(0, again.Added);
    }

    [Fact]
    public async Task Vehicles_with_a_bracketed_fleet_code_are_imported_by_their_plate()
    {
        await using var h = await LocalDbHarness.CreateAsync();
        await h.ProvisionAndSignInAsync();
        var rows = Csv("Vehicle No\nUP81AG1658 (CH-5625)\nUP81AG1659 (CH-5622)\nUP81AG1658 (CH-5625)\n");

        var result = await h.RunAsync<ProjectDataImportService, ImportResult>(s => s.ImportAsync(ImportKind.Vehicles, rows));

        Assert.Equal(2, result.Added);
        Assert.Equal(1, result.Skipped);
        Assert.Equal(0, result.Failed);
        var vehicles = await h.RunAsync<FleetService, IReadOnlyList<VehicleSummary>>(f => f.ListVehiclesAsync(false));
        Assert.Equal(["UP81AG1658", "UP81AG1659"], vehicles.Select(v => v.Number));
        Assert.Equal("CH-5625", vehicles[0].Owner);
    }

    [Fact]
    public async Task Waste_types_sources_and_destinations_generate_codes_and_honour_one_default()
    {
        await using var h = await LocalDbHarness.CreateAsync();
        await h.ProvisionAndSignInAsync();

        var waste = await h.RunAsync<ProjectDataImportService, ImportResult>(s => s.ImportAsync(ImportKind.WasteTypes, Csv("Waste Type,Category\nWet waste,Organic\nDry waste,Recyclable\nWet waste,\n")));
        Assert.Equal((2, 1, 0), (waste.Added, waste.Skipped, waste.Failed));
        var materials = await h.RunAsync<MasterDataService, IReadOnlyList<MaterialSummary>>(m => m.ListMaterialsAsync());
        Assert.Contains(materials, m => m.Name == "Wet waste" && m.Code == "WETWASTE" && m.Category == "Organic");

        var sources = await h.RunAsync<ProjectDataImportService, ImportResult>(s => s.ImportAsync(ImportKind.Sources, Csv("Name,Location\nWard 12,North\nWard 13,South\n")));
        Assert.Equal(2, sources.Added);

        var destinations = await h.RunAsync<ProjectDataImportService, ImportResult>(s => s.ImportAsync(ImportKind.Destinations, Csv("Code,Name,Default\nA,Line A,yes\nB,Line B,yes\n")));
        Assert.Equal(2, destinations.Added);
        var list = await h.RunAsync<FleetService, IReadOnlyList<DestinationSummary>>(f => f.ListDestinationsAsync(false));
        Assert.Equal("A", Assert.Single(list, d => d.IsDefault).Code);
    }

    [Fact]
    public async Task Missing_column_is_reported_without_importing()
    {
        await using var h = await LocalDbHarness.CreateAsync();
        await h.ProvisionAndSignInAsync();
        var ex = await Assert.ThrowsAsync<DomainException>(() =>
            h.RunAsync<ProjectDataImportService, ImportResult>(s => s.ImportAsync(ImportKind.Vehicles, Csv("Driver,Owner\nRamesh,ABC\n"))));
        Assert.Equal("import.column_missing", ex.Code);
    }

    [Fact]
    public void Templates_import_back_cleanly()
    {
        foreach (var kind in Enum.GetValues<ImportKind>())
        {
            var csv = TabularFile.WriteCsv(ProjectDataImportService.Template(kind));
            Assert.Equal(2, Csv(csv).Count);
        }
    }

    private static MemoryStream BuildXlsx()
    {
        var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            Add(zip, "xl/workbook.xml", "<workbook xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\"><sheets><sheet name=\"Data\" sheetId=\"1\" r:id=\"rId9\"/></sheets></workbook>");
            Add(zip, "xl/_rels/workbook.xml.rels", "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId9\" Target=\"worksheets/sheet7.xml\" Type=\"x\"/></Relationships>");
            Add(zip, "xl/sharedStrings.xml", "<sst xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"><si><t>Vehicle No</t></si><si><t>Vehicle Type</t></si><si><t>Tare (kg)</t></si><si><t>UP85AB1234</t></si><si><t>Tipper</t></si><si><t>UP85CD5678</t></si></sst>");
            Add(zip, "xl/worksheets/sheet7.xml", "<worksheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"><sheetData>"
                + "<row r=\"1\"><c r=\"A1\" t=\"s\"><v>0</v></c><c r=\"B1\" t=\"s\"><v>1</v></c><c r=\"C1\" t=\"s\"><v>2</v></c></row>"
                + "<row r=\"2\"><c r=\"A2\" t=\"s\"><v>3</v></c><c r=\"B2\" t=\"s\"><v>4</v></c><c r=\"C2\"><v>9870</v></c></row>"
                + "<row r=\"3\"><c r=\"A3\" t=\"s\"><v>5</v></c><c r=\"C3\"><v>7000</v></c></row>"
                + "</sheetData></worksheet>");
        }

        buffer.Position = 0;
        return buffer;
    }

    private static void Add(ZipArchive zip, string name, string xml)
    {
        using var writer = new StreamWriter(zip.CreateEntry(name).Open(), new UTF8Encoding(false));
        writer.Write(xml);
    }
}
