using MRF.Weighment.Application.Printing;
using MRF.Weighment.ClientConfiguration;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;

namespace MRF.Weighment.Printing;

/// <summary>
/// QuestPDF licence the deploying organisation qualifies for. The Community licence is free only
/// for organisations under the revenue limit in QuestPDF's licence terms; otherwise a paid
/// Professional or Enterprise licence is required. This must be set explicitly in configuration.
/// </summary>
public enum QuestPdfLicense
{
    Community = 0,
    Professional = 1,
    Enterprise = 2,
}

/// <summary>
/// Renders weighment slips. The same document produces the PDF (export) and the page images
/// (preview and printing), so what the operator previews is exactly what is printed or saved.
/// </summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1822", Justification = "Instance API guarantees the QuestPDF licence was configured (constructor) before rendering.")]
public sealed class SlipRenderer
{
    public const int A4PrintDpi = 300;
    public const int ThermalPrintDpi = 203;


    public SlipRenderer(QuestPdfLicense license)
    {
        QuestPDF.Settings.License = license switch
        {
            QuestPdfLicense.Professional => LicenseType.Professional,
            QuestPdfLicense.Enterprise => LicenseType.Enterprise,
            _ => LicenseType.Community,
        };
    }

    public static bool IsThermal(SlipLayout layout) => layout is SlipLayout.Thermal80mm or SlipLayout.Thermal58mm;

    public byte[] RenderPdf(SlipData slip) => CreateDocument(slip).GeneratePdf();

    /// <summary>PNG page images at the given resolution (one or more pages per copy).</summary>
    public IReadOnlyList<byte[]> RenderImages(SlipData slip, int dpi) =>
        CreateDocument(slip).GenerateImages(new ImageGenerationSettings { ImageFormat = ImageFormat.Png, RasterDpi = dpi }).ToList();

    public static int PrintDpiFor(SlipLayout layout) => IsThermal(layout) ? ThermalPrintDpi : A4PrintDpi;

    private static Document CreateDocument(SlipData slip)
    {
        ArgumentNullException.ThrowIfNull(slip);
        var copies = Math.Clamp(slip.Template.CopiesPerPrint, 1, 3);
        return Document.Create(container =>
        {
            for (var copy = 1; copy <= copies; copy++)
            {
                var copyLabel = copies > 1 ? $"Copy {copy} of {copies}" : null;
                container.Page(page =>
                {
                    if (IsThermal(slip.Template.Layout))
                    {
                        ComposeThermal(page, slip, copyLabel);
                    }
                    else if (slip.Template.Layout == SlipLayout.Aligarh)
                    {
                        ComposeAligarh(page, slip, copyLabel);
                    }
                    else
                    {
                        ComposeA4(page, slip, copyLabel);
                    }
                });
            }
        }).WithMetadata(new DocumentMetadata { Title = $"Weighment slip {slip.SlipNumber}", Author = slip.CompanyName, Creator = "MRF Weighment" });
    }

    private static void ComposeA4(PageDescriptor page, SlipData slip, string? copyLabel)
    {
        page.Size(PageSizes.A4);
        page.Margin(14, Unit.Millimetre);
        page.DefaultTextStyle(t => t.FontSize(10));

        if (slip.Watermark is { } watermark)
        {
            // Behind the content, so the watermark can never hide a weight or signature.
            page.Background().AlignCenter().AlignMiddle().Rotate(-35)
                .Text(watermark).FontSize(90).Bold().FontColor(Colors.Grey.Lighten2);
        }

        page.Content().Column(col =>
        {
            col.Spacing(10);

            // Header: logo, company, slip identity.
            col.Item().Row(row =>
            {
                if (!slip.CompanyLogo.IsEmpty)
                {
                    row.ConstantItem(32, Unit.Millimetre).MaxHeight(22, Unit.Millimetre).Image(slip.CompanyLogo.ToArray()).FitArea();
                    row.ConstantItem(4, Unit.Millimetre);
                }

                row.RelativeItem().Column(c =>
                {
                    c.Item().Text(slip.CompanyName).FontSize(16).Bold();
                    c.Item().Text(slip.CompanyAddress).FontSize(9);
                    if (slip.CompanyContact is { } contact)
                    {
                        c.Item().Text(contact).FontSize(9);
                    }

                    c.Item().Text("Site: " + slip.SiteName).FontSize(9);
                });

                row.ConstantItem(62, Unit.Millimetre).AlignRight().Column(c =>
                {
                    c.Item().AlignRight().Text(slip.Template.Title).FontSize(14).Bold();
                    c.Item().AlignRight().Text(slip.SlipNumber).FontSize(13).Bold();
                    c.Item().AlignRight().Text(slip.Direction).FontSize(10);
                    if (slip.Watermark is { } banner)
                    {
                        c.Item().AlignRight().Text($"*** {banner} ***").Bold();
                    }
                });
            });

            col.Item().LineHorizontal(1).LineColor(Colors.Grey.Medium);

            // Details.
            col.Item().Table(table =>
            {
                table.ColumnsDefinition(c =>
                {
                    c.ConstantColumn(38, Unit.Millimetre);
                    c.RelativeColumn();
                    c.ConstantColumn(38, Unit.Millimetre);
                    c.RelativeColumn();
                });

                void Pair(string label, string? value)
                {
                    table.Cell().PaddingVertical(2).Text(label).SemiBold();
                    table.Cell().PaddingVertical(2).Text(value ?? string.Empty);
                }

                Pair("Vehicle number", slip.VehicleNumber);
                Pair("Material", slip.Material);
                if (slip.VehicleType is not null)
                {
                    Pair("Vehicle type", slip.VehicleType);
                }

                if (slip.Source is not null || slip.Destination is not null)
                {
                    Pair("Source", slip.Source ?? "-");
                    Pair("Destination", slip.Destination ?? "-");
                }

                if (slip.Template.ShowParty)
                {
                    Pair(slip.PartyLabel, slip.PartyName ?? "-");
                }

                if (slip.Template.ShowDriver)
                {
                    Pair("Driver", JoinNonEmpty(slip.DriverName, slip.DriverMobile) ?? "-");
                }
            });

            // Weights.
            col.Item().Table(table =>
            {
                table.ColumnsDefinition(c =>
                {
                    c.ConstantColumn(24, Unit.Millimetre);
                    c.RelativeColumn(1.3f);
                    c.RelativeColumn(1.4f);
                    if (slip.Template.ShowCaptureMode)
                    {
                        c.RelativeColumn(0.9f);
                    }

                    c.RelativeColumn(1.2f);
                });

                static IContainer Head(IContainer c) => c.Background(Colors.Grey.Lighten3).Border(0.5f).BorderColor(Colors.Grey.Medium).Padding(4);
                static IContainer Cell(IContainer c) => c.Border(0.5f).BorderColor(Colors.Grey.Medium).Padding(4);

                table.Header(h =>
                {
                    h.Cell().Element(Head).Text(string.Empty);
                    h.Cell().Element(Head).AlignRight().Text("Weight").SemiBold();
                    h.Cell().Element(Head).Text("Date & time").SemiBold();
                    if (slip.Template.ShowCaptureMode)
                    {
                        h.Cell().Element(Head).Text("Capture").SemiBold();
                    }

                    h.Cell().Element(Head).Text("Operator").SemiBold();
                });

                foreach (var line in new[] { slip.Gross, slip.Tare })
                {
                    table.Cell().Element(Cell).Text(line.Label).SemiBold();
                    table.Cell().Element(Cell).AlignRight().Text(line.Weight).FontSize(12);
                    table.Cell().Element(Cell).Text(line.Time);
                    if (slip.Template.ShowCaptureMode)
                    {
                        table.Cell().Element(Cell).Text(line.CaptureMode);
                    }

                    table.Cell().Element(Cell).Text(line.Operator);
                }
            });

            col.Item().AlignRight().Border(1.5f).Padding(8).Row(row =>
            {
                row.AutoItem().AlignMiddle().PaddingRight(12).Text("NET WEIGHT").FontSize(12).Bold();
                row.AutoItem().Text(slip.NetWeight).FontSize(22).Bold();
            });

            if (slip.Template.ShowRemarks && !string.IsNullOrWhiteSpace(slip.Remarks))
            {
                col.Item().Text(t =>
                {
                    t.Span("Remarks: ").SemiBold();
                    t.Span(slip.Remarks);
                });
            }

            // Signatures.
            col.Item().PaddingTop(28).Row(row =>
            {
                row.Spacing(12, Unit.Millimetre);
                foreach (var label in slip.Template.SignatureLabels)
                {
                    row.RelativeItem().Column(c =>
                    {
                        c.Item().LineHorizontal(0.75f);
                        c.Item().AlignCenter().Text(label).FontSize(9);
                    });
                }
            });
        });

        page.Footer().Column(c =>
        {
            if (!string.IsNullOrWhiteSpace(slip.Template.FooterText))
            {
                c.Item().Text(slip.Template.FooterText).FontSize(8);
            }

            c.Item().Text(PrintLine(slip, copyLabel)).FontSize(7).FontColor(Colors.Grey.Darken1);
        });
    }

    private static void ComposeThermal(PageDescriptor page, SlipData slip, string? copyLabel)
    {
        var widthMm = slip.Template.Layout == SlipLayout.Thermal58mm ? 58f : 80f;
        page.ContinuousSize(widthMm, Unit.Millimetre);
        page.Margin(3, Unit.Millimetre);
        page.DefaultTextStyle(t => t.FontSize(widthMm < 70 ? 7 : 8.5f));

        page.Content().Column(col =>
        {
            col.Spacing(3);
            if (!slip.CompanyLogo.IsEmpty)
            {
                col.Item().AlignCenter().MaxHeight(14, Unit.Millimetre).Image(slip.CompanyLogo.ToArray()).FitArea();
            }

            col.Item().AlignCenter().Text(slip.CompanyName).Bold().FontSize(widthMm < 70 ? 9 : 11);
            col.Item().AlignCenter().Text(slip.CompanyAddress).FontSize(7);
            col.Item().AlignCenter().Text(slip.SiteName).FontSize(7);
            col.Item().LineHorizontal(0.5f);
            col.Item().AlignCenter().Text(slip.Template.Title).Bold();

            // Thermal printers cannot print a grey watermark reliably: use a clear banner instead.
            if (slip.Watermark is { } banner)
            {
                col.Item().AlignCenter().Text($"*** {banner} ***").Bold().FontSize(widthMm < 70 ? 9 : 11);
            }

            void Line(string label, string? value)
            {
                col.Item().Row(r =>
                {
                    r.ConstantItem(widthMm < 70 ? 15 : 20, Unit.Millimetre).Text(label).SemiBold();
                    r.RelativeItem().Text(value ?? "-");
                });
            }

            Line("Slip", slip.SlipNumber);
            Line("Type", slip.Direction);
            Line("Vehicle", slip.VehicleNumber);
            if (slip.VehicleType is not null)
            {
                Line("V. type", slip.VehicleType);
            }

            Line("Material", slip.Material);
            if (slip.Source is not null)
            {
                Line("Source", slip.Source);
            }

            if (slip.Destination is not null)
            {
                Line("Dest.", slip.Destination);
            }

            if (slip.Template.ShowParty)
            {
                Line(slip.PartyLabel, slip.PartyName);
            }

            if (slip.Template.ShowDriver)
            {
                Line("Driver", JoinNonEmpty(slip.DriverName, slip.DriverMobile));
            }

            col.Item().LineHorizontal(0.5f);
            foreach (var w in new[] { slip.Gross, slip.Tare })
            {
                col.Item().Row(r =>
                {
                    r.RelativeItem().Text(w.Label).SemiBold();
                    r.RelativeItem().AlignRight().Text(w.Weight).SemiBold();
                });
                col.Item().Text(slip.Template.ShowCaptureMode ? $"{w.Time} · {w.CaptureMode} · {w.Operator}" : $"{w.Time} · {w.Operator}").FontSize(6.5f);
            }

            col.Item().LineHorizontal(0.5f);
            col.Item().Row(r =>
            {
                r.RelativeItem().Text("NET").Bold().FontSize(widthMm < 70 ? 10 : 12);
                r.RelativeItem().AlignRight().Text(slip.NetWeight).Bold().FontSize(widthMm < 70 ? 10 : 12);
            });

            if (slip.Template.ShowRemarks && !string.IsNullOrWhiteSpace(slip.Remarks))
            {
                col.Item().Text("Remarks: " + slip.Remarks).FontSize(7);
            }

            foreach (var label in slip.Template.SignatureLabels)
            {
                col.Item().PaddingTop(14).LineHorizontal(0.5f);
                col.Item().AlignCenter().Text(label).FontSize(6.5f);
            }

            if (!string.IsNullOrWhiteSpace(slip.Template.FooterText))
            {
                col.Item().PaddingTop(4).AlignCenter().Text(slip.Template.FooterText).FontSize(6.5f);
            }

            col.Item().PaddingTop(4).AlignCenter().Text(PrintLine(slip, copyLabel)).FontSize(6);
        });
    }

    private static void ComposeAligarh(PageDescriptor page, SlipData slip, string? copyLabel)
    {
        page.ContinuousSize(PageSizes.A4.Width);
        page.MarginHorizontal(10, Unit.Millimetre);
        page.MarginVertical(4, Unit.Millimetre);
        page.DefaultTextStyle(t => t.FontSize(10));

        page.Content().Column(col =>
        {
            col.Spacing(2);

            // Dot-matrix printers turn a grey watermark into scattered dots: use a clear black banner instead.
            if (slip.Watermark is { } banner)
            {
                col.Item().AlignCenter().Text($"*** {banner} ***").Bold().FontSize(12);
            }

            // Centered company header
            col.Item().AlignCenter().Text("ECOSTAN INFRA PVT. LTD.").FontSize(16).Bold();
            col.Item().AlignCenter().Text("Sasni Gate Mathura Road Aligarh").FontSize(10).Bold();

            // Slip & vehicle details (two columns)
            col.Item().PaddingTop(2).Row(row =>
            {
                row.RelativeItem().Table(table =>
                {
                    table.ColumnsDefinition(c =>
                    {
                        c.ConstantColumn(34, Unit.Millimetre);
                        c.ConstantColumn(4, Unit.Millimetre);
                        c.RelativeColumn();
                    });

                    AligarhRow(table, "Weigh slip no", slip.SlipNumber);
                    AligarhRow(table, "Vehicle no", slip.VehicleNumber);
                    AligarhRow(table, "Material", slip.Material);
                });

                row.ConstantItem(8, Unit.Millimetre);

                row.RelativeItem().Table(table =>
                {
                    table.ColumnsDefinition(c =>
                    {
                        c.ConstantColumn(34, Unit.Millimetre);
                        c.ConstantColumn(4, Unit.Millimetre);
                        c.RelativeColumn();
                    });

                    AligarhRow(table, "Customer Name", slip.Source ?? slip.PartyName ?? "-");
                    AligarhRow(table, "Vehicle Type", slip.VehicleType ?? "-");
                });
            });

            // Weights & timestamps (two columns)
            col.Item().PaddingTop(4).Row(row =>
            {
                row.RelativeItem().Table(table =>
                {
                    table.ColumnsDefinition(c =>
                    {
                        c.ConstantColumn(34, Unit.Millimetre);
                        c.ConstantColumn(4, Unit.Millimetre);
                        c.RelativeColumn();
                    });

                    AligarhRow(table, "Gross Weight", slip.Gross.Weight);
                    AligarhRow(table, "Tare Weight", slip.Tare.Weight);
                    AligarhRow(table, "Net weight", slip.NetWeight, bold: true, fontSize: 11);
                });

                row.ConstantItem(8, Unit.Millimetre);

                row.RelativeItem().Table(table =>
                {
                    table.ColumnsDefinition(c =>
                    {
                        c.ConstantColumn(38, Unit.Millimetre);
                        c.ConstantColumn(4, Unit.Millimetre);
                        c.RelativeColumn();
                    });

                    AligarhRow(table, "Gross Date & Time", slip.Gross.Time);
                    AligarhRow(table, "Tare Date & Time", slip.Tare.Time);
                });
            });

            // Footer: optional copy label on left, Operator signature on right
            col.Item().PaddingTop(10).Row(row =>
            {
                row.RelativeItem().Text(copyLabel ?? string.Empty).FontSize(8).FontColor(Colors.Grey.Darken1);
                row.AutoItem().AlignRight().Text("Signature").FontSize(10);
            });
        });
    }

    private static void AligarhRow(TableDescriptor table, string label, string value, bool bold = false, float fontSize = 10)
    {
        table.Cell().PaddingVertical(1).Text(t =>
        {
            var span = t.Span(label).FontSize(fontSize);
            if (bold)
            {
                span.Bold();
            }
        });
        table.Cell().PaddingVertical(1).Text(t =>
        {
            var span = t.Span(":").FontSize(fontSize);
            if (bold)
            {
                span.Bold();
            }
        });
        table.Cell().PaddingVertical(1).Text(t =>
        {
            var span = t.Span(value).FontSize(fontSize);
            if (bold)
            {
                span.Bold();
            }
        });
    }

    private static string PrintLine(SlipData slip, string? copyLabel)
    {
        var kind = slip.PrintNumber == 1 && slip.Watermark is null ? "Original" : $"Print #{slip.PrintNumber}";
        var copy = copyLabel is null ? string.Empty : $" · {copyLabel}";
        return $"{kind}{copy} · Printed {slip.PrintedAt} by {slip.PrintedBy}";
    }

    private static string? JoinNonEmpty(params string?[] parts)
    {
        var joined = string.Join("  ", parts.Where(p => !string.IsNullOrWhiteSpace(p)));
        return joined.Length == 0 ? null : joined;
    }
}
