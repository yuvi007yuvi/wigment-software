using MRF.Weighment.Application.Reports;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;

namespace MRF.Weighment.Printing;

/// <summary>Text around the report that the screen knows and the report model does not.</summary>
/// <param name="Title">Heading, e.g. "Weighment report".</param>
/// <param name="CompanyName">Client name shown at the top.</param>
/// <param name="SiteName">Site code and name.</param>
/// <param name="FilterText">The filters the report was run with.</param>
/// <param name="UnitLabel">Weight unit of the site, e.g. "kg" or "MT".</param>
/// <param name="FormatWeight">A kilogram value in the site's unit, as text.</param>
/// <param name="FormatTime">A UTC instant in site-local time, as text.</param>
/// <param name="PrintedBy">Signed-in user.</param>
/// <param name="PrintedAt">When the report was printed, in site-local time.</param>
public sealed record ReportPrintInfo(
    string Title,
    string CompanyName,
    string SiteName,
    string FilterText,
    string UnitLabel,
    Func<decimal, string> FormatWeight,
    Func<DateTimeOffset?, string> FormatTime,
    string PrintedBy,
    string PrintedAt);

/// <summary>
/// Renders the Reports screen to paper: A4 landscape, totals per vehicle type first, then every slip with a
/// totals row. One document produces both the PDF and the page images that are sent to the printer.
/// </summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1822", Justification = "Instance API guarantees the QuestPDF licence was configured (constructor) before rendering.")]
public sealed class ReportRenderer
{
    public const int PrintDpi = 200;

    private const string HeaderColor = "#E8EDF2";
    private const string TotalColor = "#F4F6F8";

    public ReportRenderer(QuestPdfLicense license)
    {
        QuestPdfLicensing.Apply(license);
    }

    public byte[] RenderPdf(WeighmentReport report, ReportPrintInfo info) => CreateDocument(report, info).GeneratePdf();

    /// <summary>PNG page images at the given resolution, one per printed page.</summary>
    public IReadOnlyList<byte[]> RenderImages(WeighmentReport report, ReportPrintInfo info, int dpi = PrintDpi) =>
        CreateDocument(report, info).GenerateImages(new ImageGenerationSettings { ImageFormat = ImageFormat.Png, RasterDpi = dpi }).ToList();

    private static Document CreateDocument(WeighmentReport report, ReportPrintInfo info)
    {
        ArgumentNullException.ThrowIfNull(report);
        ArgumentNullException.ThrowIfNull(info);

        return Document.Create(container => container.Page(page =>
        {
            page.Size(PageSizes.A4.Landscape());
            page.Margin(10, Unit.Millimetre);
            page.DefaultTextStyle(t => t.FontSize(8));

            page.Header().Column(c =>
            {
                c.Item().Row(row =>
                {
                    row.RelativeItem().Column(left =>
                    {
                        left.Item().Text(info.CompanyName).FontSize(14).Bold();
                        left.Item().Text("Site: " + info.SiteName).FontSize(9);
                    });
                    row.ConstantItem(90, Unit.Millimetre).AlignRight().Column(right =>
                    {
                        right.Item().AlignRight().Text(info.Title).FontSize(14).Bold();
                        right.Item().AlignRight().Text($"Printed {info.PrintedAt} by {info.PrintedBy}").FontSize(8);
                    });
                });

                c.Item().PaddingTop(2).Text(info.FilterText).FontSize(8);
                c.Item().PaddingTop(3).LineHorizontal(1).LineColor(Colors.Grey.Medium);
            });

            page.Content().PaddingTop(6).Column(col =>
            {
                col.Spacing(10);
                col.Item().Element(c => ComposeByVehicleType(c, report, info));
                col.Item().Element(c => ComposeSlips(c, report, info));
            });

            page.Footer().AlignCenter().Text(t =>
            {
                t.DefaultTextStyle(s => s.FontSize(8));
                t.Span("Page ");
                t.CurrentPageNumber();
                t.Span(" of ");
                t.TotalPages();
            });
        })).WithMetadata(new DocumentMetadata { Title = info.Title, Author = info.CompanyName, Creator = "MRF Weighment" });
    }

    private static void ComposeByVehicleType(IContainer container, WeighmentReport report, ReportPrintInfo info)
    {
        container.Column(col =>
        {
            col.Item().PaddingBottom(3).Text("Totals by vehicle type").FontSize(10).Bold();
            col.Item().Table(table =>
            {
                table.ColumnsDefinition(c =>
                {
                    c.RelativeColumn(4);
                    c.RelativeColumn();
                    c.RelativeColumn();
                    c.RelativeColumn();
                    c.RelativeColumn();
                    c.RelativeColumn(2);
                });

                table.Header(h =>
                {
                    HeaderCell(h, "Vehicle type", alignRight: false);
                    HeaderCell(h, "Slips", alignRight: true);
                    HeaderCell(h, "Completed", alignRight: true);
                    HeaderCell(h, "Open", alignRight: true);
                    HeaderCell(h, "Cancelled", alignRight: true);
                    HeaderCell(h, $"Total net ({info.UnitLabel})", alignRight: true);
                });

                foreach (var type in report.ByVehicleType)
                {
                    TypeCells(table, type.VehicleTypeName, type.Totals, info, bold: false);
                }

                TypeCells(table, "TOTAL", report.Totals, info, bold: true);
            });

            col.Item().PaddingTop(2).Text("Total net counts completed slips only; open and cancelled slips are counted but carry no tonnage.").FontSize(7).Italic();
        });
    }

    private static void TypeCells(TableDescriptor table, string name, ReportTotals totals, ReportPrintInfo info, bool bold)
    {
        BodyCell(table, name, alignRight: false, bold, bold);
        BodyCell(table, totals.Count.ToString(System.Globalization.CultureInfo.CurrentCulture), alignRight: true, bold, bold);
        BodyCell(table, totals.Completed.ToString(System.Globalization.CultureInfo.CurrentCulture), alignRight: true, bold, bold);
        BodyCell(table, totals.Open.ToString(System.Globalization.CultureInfo.CurrentCulture), alignRight: true, bold, bold);
        BodyCell(table, totals.Cancelled.ToString(System.Globalization.CultureInfo.CurrentCulture), alignRight: true, bold, bold);
        BodyCell(table, info.FormatWeight(totals.NetKg), alignRight: true, bold, bold);
    }

    private static void ComposeSlips(IContainer container, WeighmentReport report, ReportPrintInfo info)
    {
        container.Column(col =>
        {
            col.Item().PaddingBottom(3).Text($"Slips ({report.Totals.Count})").FontSize(10).Bold();
            col.Item().Table(table =>
            {
                table.ColumnsDefinition(c =>
                {
                    c.RelativeColumn(2.2f); // slip
                    c.RelativeColumn(2.3f); // date and time (dd-MM-yyyy HH:mm:ss stays on one line)
                    c.RelativeColumn(1.4f); // vehicle
                    c.RelativeColumn(1.3f); // vehicle type
                    c.RelativeColumn(1.4f); // material
                    c.RelativeColumn(1.6f); // party
                    c.RelativeColumn(1.2f); // source
                    c.RelativeColumn(1.2f); // destination
                    c.RelativeColumn(1f);   // direction
                    c.RelativeColumn(1.1f); // gross
                    c.RelativeColumn(1.1f); // tare
                    c.RelativeColumn(1.1f); // net
                    c.RelativeColumn(1.2f); // driver
                    c.RelativeColumn(1.2f); // status ("Completed" stays on one line)
                });

                table.Header(h =>
                {
                    HeaderCell(h, "Slip no", alignRight: false);
                    HeaderCell(h, "Date & time", alignRight: false);
                    HeaderCell(h, "Vehicle", alignRight: false);
                    HeaderCell(h, "Vehicle type", alignRight: false);
                    HeaderCell(h, "Material", alignRight: false);
                    HeaderCell(h, "Party", alignRight: false);
                    HeaderCell(h, "Source", alignRight: false);
                    HeaderCell(h, "Destination", alignRight: false);
                    HeaderCell(h, "Direction", alignRight: false);
                    HeaderCell(h, $"Gross ({info.UnitLabel})", alignRight: true);
                    HeaderCell(h, $"Tare ({info.UnitLabel})", alignRight: true);
                    HeaderCell(h, $"Net ({info.UnitLabel})", alignRight: true);
                    HeaderCell(h, "Driver", alignRight: false);
                    HeaderCell(h, "Status", alignRight: false);
                });

                foreach (var r in report.Rows)
                {
                    BodyCell(table, r.SlipNumber, alignRight: false);
                    BodyCell(table, info.FormatTime(r.CapturedAtUtc), alignRight: false);
                    BodyCell(table, r.VehicleNumber, alignRight: false);
                    BodyCell(table, r.VehicleTypeName ?? WeighmentReport.NoVehicleType, alignRight: false);
                    BodyCell(table, r.MaterialName, alignRight: false);
                    BodyCell(table, r.PartyName ?? string.Empty, alignRight: false);
                    BodyCell(table, r.SourceName ?? string.Empty, alignRight: false);
                    BodyCell(table, r.DestinationName ?? string.Empty, alignRight: false);
                    BodyCell(table, r.Direction.ToString(), alignRight: false);
                    BodyCell(table, r.GrossKg is { } g ? info.FormatWeight(g) : string.Empty, alignRight: true);
                    BodyCell(table, r.TareKg is { } t ? info.FormatWeight(t) : string.Empty, alignRight: true);
                    BodyCell(table, r.NetKg is { } n ? info.FormatWeight(n) : string.Empty, alignRight: true);
                    BodyCell(table, r.DriverName ?? string.Empty, alignRight: false);
                    BodyCell(table, r.Status.ToString(), alignRight: false);
                }

                // Totals row: how many slips, and the net weight of the completed ones.
                table.Cell().ColumnSpan(9).Background(TotalColor).BorderTop(1).BorderColor(Colors.Grey.Medium).PaddingVertical(3).PaddingHorizontal(2)
                    .Text($"TOTAL  ·  {report.Totals.Count} slip(s)").Bold();
                table.Cell().ColumnSpan(2).Background(TotalColor).BorderTop(1).BorderColor(Colors.Grey.Medium).PaddingVertical(3).PaddingHorizontal(2)
                    .AlignRight().Text("Net (completed)").Bold();
                table.Cell().Background(TotalColor).BorderTop(1).BorderColor(Colors.Grey.Medium).PaddingVertical(3).PaddingHorizontal(2)
                    .AlignRight().Text(info.FormatWeight(report.Totals.NetKg)).Bold();
                table.Cell().ColumnSpan(2).Background(TotalColor).BorderTop(1).BorderColor(Colors.Grey.Medium).PaddingVertical(3).PaddingHorizontal(2)
                    .Text($"{report.Totals.Completed} completed").Bold();
            });
        });
    }

    private static void HeaderCell(TableCellDescriptor header, string text, bool alignRight)
    {
        var cell = header.Cell().Background(HeaderColor).BorderBottom(1).BorderColor(Colors.Grey.Medium).PaddingVertical(3).PaddingHorizontal(2);
        (alignRight ? cell.AlignRight() : cell).Text(text).Bold();
    }

    private static void BodyCell(TableDescriptor table, string text, bool alignRight, bool bold = false, bool shaded = false)
    {
        var cell = table.Cell().Background(shaded ? TotalColor : Colors.White).BorderBottom(0.5f).BorderColor(Colors.Grey.Lighten2).PaddingVertical(2).PaddingHorizontal(2);
        var aligned = alignRight ? cell.AlignRight() : cell;
        var span = aligned.Text(text);
        if (bold)
        {
            span.Bold();
        }
    }
}
