using System.Globalization;
using MRF.Weighment.Domain.Common;
using MRF.Weighment.Domain.Weighing;

namespace MRF.Weighment.Application.Weighing;

/// <summary>One weighment from a weighbridge sheet, with its times already placed on the 24-hour clock (site local time).</summary>
public sealed record SheetSlip(
    int Line,
    string SheetNumber,
    VehicleNumber Vehicle,
    string PartyName,
    string MaterialName,
    string VehicleTypeName,
    decimal FirstKg,
    DateTime FirstLocal,
    decimal SecondKg,
    DateTime SecondLocal);

/// <summary>
/// Reads the old weighbridge's export: "Weigh slip no, Vehicle no, Customer Name, Material, Vehicle Type,
/// Wt1, Date1, Time1, Wt2, Date2, Time2, NetWt". Only the rows of the asked days are read.
/// </summary>
/// <remarks>
/// That export writes a 12-hour clock without AM/PM ("01:05"). Slips are numbered in the order they were
/// weighed, so within a day each time is the earliest reading of the clock that is not before the slip
/// above it. A sheet whose order does not allow that is refused, never guessed.
/// </remarks>
public static class SlipSheet
{
    private const int MaxRows = 20_000;

    public static IReadOnlyList<SheetSlip> Parse(IReadOnlyList<string[]> rows, DateOnly from, DateOnly to)
    {
        ArgumentNullException.ThrowIfNull(rows);
        if (rows.Count > MaxRows)
        {
            throw new DomainException("sheet.too_large", $"The file has more than {MaxRows} rows. Split it into smaller files.");
        }

        var headerIndex = 0;
        while (headerIndex < rows.Count && rows[headerIndex].All(string.IsNullOrWhiteSpace))
        {
            headerIndex++;
        }

        if (headerIndex == rows.Count)
        {
            throw new DomainException("sheet.empty", "The file is empty.");
        }

        var headings = rows[headerIndex].Select(Key).ToList();
        var number = Column(headings, "Weigh slip no");
        var vehicle = Column(headings, "Vehicle no");
        var party = Column(headings, "Customer Name");
        var material = Column(headings, "Material");
        var type = Column(headings, "Vehicle Type");
        var weight1 = Column(headings, "Wt1");
        var date1 = Column(headings, "Date1");
        var time1 = Column(headings, "Time1");
        var weight2 = Column(headings, "Wt2");
        var date2 = Column(headings, "Date2");
        var time2 = Column(headings, "Time2");
        var net = Column(headings, "NetWt");

        var wanted = new List<(int Line, string[] Cells, long Number, DateOnly Date)>();
        for (var i = headerIndex + 1; i < rows.Count; i++)
        {
            var cells = rows[i];
            if (cells.All(string.IsNullOrWhiteSpace))
            {
                continue;
            }

            var line = i + 1;
            var date = ParseDate(Cell(cells, date1), line);
            if (date < from || date > to)
            {
                continue;
            }

            if (!long.TryParse(Cell(cells, number), NumberStyles.Integer, CultureInfo.InvariantCulture, out var sheetNumber))
            {
                throw Fail(line, "the slip number is not a number");
            }

            wanted.Add((line, cells, sheetNumber, date));
        }

        if (wanted.Select(w => w.Number).Distinct().Count() != wanted.Count)
        {
            throw new DomainException("sheet.duplicate_number", "A slip number appears twice in the chosen days.");
        }

        var result = new List<SheetSlip>(wanted.Count);
        foreach (var day in wanted.GroupBy(w => w.Date).OrderBy(g => g.Key))
        {
            var previous = day.Key.ToDateTime(TimeOnly.MinValue);
            foreach (var (line, cells, _, date) in day.OrderBy(w => w.Number))
            {
                var first = Earliest(date, Cell(cells, time1), previous, line);
                previous = first;
                var secondDate = ParseDate(Cell(cells, date2), line);
                var midnight = secondDate.ToDateTime(TimeOnly.MinValue);
                var second = Earliest(secondDate, Cell(cells, time2), first > midnight ? first : midnight, line);

                var firstKg = ParseKg(Cell(cells, weight1), line);
                var secondKg = ParseKg(Cell(cells, weight2), line);
                if (Math.Abs(firstKg - secondKg) != ParseKg(Cell(cells, net), line))
                {
                    throw Fail(line, "NetWt is not the difference of Wt1 and Wt2");
                }

                var materialName = Cell(cells, material);
                if (materialName.Length == 0)
                {
                    throw Fail(line, "the material is empty");
                }

                VehicleNumber parsed;
                try
                {
                    parsed = VehicleNumber.Parse(Cell(cells, vehicle));
                }
                catch (DomainException ex)
                {
                    throw Fail(line, ex.Message);
                }

                result.Add(new SheetSlip(
                    line, Cell(cells, number), parsed, Cell(cells, party), materialName, Cell(cells, type), firstKg, first, secondKg, second));
            }
        }

        return result;
    }

    private static DateTime Earliest(DateOnly date, string text, DateTime notBefore, int line)
    {
        TimeSpan time;
        if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var fraction) && fraction is >= 0 and < 1)
        {
            // A real Excel time cell is already on the 24-hour clock.
            time = TimeSpan.FromMinutes(Math.Round(fraction * 24 * 60));
        }
        else if (!TimeSpan.TryParseExact(text, ["h\\:mm", "hh\\:mm", "h\\:mm\\:ss", "hh\\:mm\\:ss"], CultureInfo.InvariantCulture, out time))
        {
            throw Fail(line, $"'{text}' is not a time");
        }

        TimeSpan[] readings = time.Hours is >= 1 and <= 12
            ? [new TimeSpan(time.Hours % 12, time.Minutes, time.Seconds), new TimeSpan((time.Hours % 12) + 12, time.Minutes, time.Seconds)]
            : [time];
        foreach (var reading in readings)
        {
            var candidate = date.ToDateTime(TimeOnly.FromTimeSpan(reading));
            if (candidate >= notBefore)
            {
                return candidate;
            }
        }

        throw Fail(line, $"time {text} is earlier than the slip above it, so it is not clear whether it is AM or PM");
    }

    private static DateOnly ParseDate(string text, int line)
    {
        if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var serial) && serial is > 20_000 and < 80_000)
        {
            return DateOnly.FromDateTime(DateTime.FromOADate(Math.Floor(serial)));
        }

        return DateOnly.TryParseExact(text, ["dd/MM/yyyy", "d/M/yyyy", "dd-MM-yyyy", "d-M-yyyy", "yyyy-MM-dd"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            ? date
            : throw Fail(line, $"'{text}' is not a date");
    }

    private static decimal ParseKg(string text, int line) =>
        decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out var kilograms) && kilograms >= 0
            ? kilograms
            : throw Fail(line, $"'{text}' is not a weight");

    private static string Key(string heading) => new([.. heading.Where(char.IsLetterOrDigit).Select(char.ToUpperInvariant)]);

    private static int Column(List<string> headings, string name)
    {
        var index = headings.IndexOf(Key(name));
        return index >= 0 ? index : throw new DomainException("sheet.column_missing", $"The file has no '{name}' column.");
    }

    private static string Cell(string[] cells, int index) => index < cells.Length ? cells[index].Trim() : string.Empty;

    private static DomainException Fail(int line, string message) => new("sheet.row", $"Row {line}: {message}.");
}
