using System.IO.Compression;
using System.Text;
using System.Xml.Linq;

namespace MRF.Weighment.Application.Common;

/// <summary>
/// Reads a simple table (rows of text cells) from a CSV file or the first sheet of an Excel
/// .xlsx workbook, and writes CSV. No external library: .xlsx is a zip of XML parts. Formulas
/// are read as their last calculated value; formatting, merged cells and other sheets are ignored.
/// </summary>
public static class TabularFile
{
    public static IReadOnlyList<string[]> Read(Stream stream, string fileName)
    {
        ArgumentNullException.ThrowIfNull(stream);
        var extension = Path.GetExtension(fileName).ToUpperInvariant();
        return extension switch
        {
            ".XLSX" or ".XLSM" => ReadXlsx(stream),
            ".CSV" or ".TXT" => ReadCsv(stream),
            ".XLS" => throw new InvalidDataException("Old .xls workbooks are not supported. In Excel use File → Save As → Excel Workbook (.xlsx) or CSV."),
            _ => throw new InvalidDataException($"Unsupported file type '{extension}'. Use .xlsx or .csv."),
        };
    }

    // ---------------- CSV ----------------
    public static IReadOnlyList<string[]> ReadCsv(Stream stream)
    {
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, leaveOpen: true);
        return ParseCsv(reader.ReadToEnd());
    }

    public static IReadOnlyList<string[]> ParseCsv(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var delimiter = DetectDelimiter(text);
        var rows = new List<string[]>();
        var row = new List<string>();
        var cell = new StringBuilder();
        var inQuotes = false;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (inQuotes)
            {
                if (c == '"')
                {
                    if (i + 1 < text.Length && text[i + 1] == '"')
                    {
                        cell.Append('"');
                        i++;
                    }
                    else
                    {
                        inQuotes = false;
                    }
                }
                else
                {
                    cell.Append(c);
                }
            }
            else if (c == '"')
            {
                inQuotes = true;
            }
            else if (c == delimiter)
            {
                row.Add(cell.ToString());
                cell.Clear();
            }
            else if (c is '\r' or '\n')
            {
                if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n')
                {
                    i++;
                }

                row.Add(cell.ToString());
                cell.Clear();
                rows.Add([.. row]);
                row.Clear();
            }
            else
            {
                cell.Append(c);
            }
        }

        if (cell.Length > 0 || row.Count > 0)
        {
            row.Add(cell.ToString());
            rows.Add([.. row]);
        }

        return rows;
    }

    /// <summary>Comma by default; semicolon or tab when the header line clearly uses one (European Excel, copy-paste).</summary>
    private static char DetectDelimiter(string text)
    {
        var end = text.IndexOfAny(['\r', '\n']);
        var header = end < 0 ? text : text[..end];
        var commas = header.Count(c => c == ',');
        var semis = header.Count(c => c == ';');
        var tabs = header.Count(c => c == '\t');
        return tabs > commas && tabs >= semis ? '\t' : semis > commas ? ';' : ',';
    }

    public static string WriteCsv(IEnumerable<IReadOnlyList<string>> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        var sb = new StringBuilder();
        foreach (var row in rows)
        {
            sb.AppendJoin(',', row.Select(Quote)).Append("\r\n");
        }

        return sb.ToString();
    }

    private static string Quote(string? value)
    {
        value ??= string.Empty;
        return value.IndexOfAny([',', '"', '\r', '\n', ';']) >= 0
            ? "\"" + value.Replace("\"", "\"\"", StringComparison.Ordinal) + "\""
            : value;
    }

    // ---------------- XLSX ----------------
    private static readonly XNamespace Main = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private static readonly XNamespace RelNs = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private static readonly XNamespace PackageRel = "http://schemas.openxmlformats.org/package/2006/relationships";

    public static IReadOnlyList<string[]> ReadXlsx(Stream stream)
    {
        ZipArchive zip;
        try
        {
            zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
        }
        catch (InvalidDataException)
        {
            throw new InvalidDataException("The file is not a valid Excel .xlsx workbook.");
        }

        using (zip)
        {
            var sheetPath = FirstSheetPath(zip);
            var sheetEntry = zip.GetEntry(sheetPath) ?? throw new InvalidDataException("The workbook has no worksheet.");
            var shared = ReadSharedStrings(zip);
            XDocument sheet;
            using (var s = sheetEntry.Open())
            {
                sheet = XDocument.Load(s);
            }

            var rows = new List<string[]>();
            foreach (var rowElement in sheet.Descendants(Main + "row"))
            {
                var cells = new SortedDictionary<int, string>();
                var nextColumn = 0;
                foreach (var c in rowElement.Elements(Main + "c"))
                {
                    var reference = (string?)c.Attribute("r");
                    var column = reference is null ? nextColumn : ColumnIndex(reference);
                    nextColumn = column + 1;
                    cells[column] = CellText(c, shared);
                }

                var rowNumber = (int?)rowElement.Attribute("r") ?? rows.Count + 1;
                while (rows.Count < rowNumber - 1)
                {
                    rows.Add([]); // keep line numbers aligned with Excel for error messages
                }

                var width = cells.Count == 0 ? 0 : cells.Keys.Max() + 1;
                var values = new string[width];
                for (var i = 0; i < width; i++)
                {
                    values[i] = cells.GetValueOrDefault(i) ?? string.Empty;
                }

                rows.Add(values);
            }

            return rows;
        }
    }

    private static string FirstSheetPath(ZipArchive zip)
    {
        const string fallback = "xl/worksheets/sheet1.xml";
        var workbookEntry = zip.GetEntry("xl/workbook.xml");
        var relsEntry = zip.GetEntry("xl/_rels/workbook.xml.rels");
        if (workbookEntry is null || relsEntry is null)
        {
            return fallback;
        }

        XDocument workbook;
        XDocument rels;
        using (var s = workbookEntry.Open())
        {
            workbook = XDocument.Load(s);
        }

        using (var s = relsEntry.Open())
        {
            rels = XDocument.Load(s);
        }

        var firstSheet = workbook.Descendants(Main + "sheet").FirstOrDefault();
        var relId = (string?)firstSheet?.Attribute(RelNs + "id");
        var target = rels.Descendants(PackageRel + "Relationship")
            .FirstOrDefault(r => (string?)r.Attribute("Id") == relId)?.Attribute("Target")?.Value;
        if (string.IsNullOrEmpty(target))
        {
            return fallback;
        }

        return target.StartsWith('/') ? target.TrimStart('/') : "xl/" + target;
    }

    private static List<string> ReadSharedStrings(ZipArchive zip)
    {
        var entry = zip.GetEntry("xl/sharedStrings.xml");
        if (entry is null)
        {
            return [];
        }

        using var s = entry.Open();
        var doc = XDocument.Load(s);
        return doc.Descendants(Main + "si")
            .Select(si => string.Concat(si.Descendants(Main + "t").Where(t => t.Parent?.Name != Main + "rPh").Select(t => t.Value)))
            .ToList();
    }

    private static string CellText(XElement c, List<string> shared)
    {
        var type = (string?)c.Attribute("t");
        if (type == "inlineStr")
        {
            return string.Concat(c.Descendants(Main + "t").Select(t => t.Value));
        }

        var value = c.Element(Main + "v")?.Value ?? string.Empty;
        return type switch
        {
            "s" when int.TryParse(value, out var index) && index >= 0 && index < shared.Count => shared[index],
            "b" => value == "1" ? "TRUE" : "FALSE",
            _ => value,
        };
    }

    private static int ColumnIndex(string reference)
    {
        var index = 0;
        foreach (var ch in reference)
        {
            if (!char.IsAsciiLetter(ch))
            {
                break;
            }

            index = (index * 26) + (char.ToUpperInvariant(ch) - 'A' + 1);
        }

        return Math.Max(0, index - 1);
    }
}
