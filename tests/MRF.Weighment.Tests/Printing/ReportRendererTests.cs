using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using MRF.Weighment.Application.Reports;
using MRF.Weighment.Domain.Weighing;
using MRF.Weighment.Printing;

namespace MRF.Weighment.Tests.Printing;

public class ReportRendererTests
{
    private static readonly ReportRenderer Renderer = new(QuestPdfLicense.Community);

    private static readonly ReportPrintInfo Info = new(
        "Weighment report",
        "Sample Recycling Pvt Ltd",
        "S1 – Main MRF",
        "Date: 01-12-2026 to 19-12-2026 · Vehicle type: All vehicle types · Slip no: all slip numbers · Status: All (cancelled shown)",
        "kg",
        kg => kg.ToString("0", CultureInfo.InvariantCulture),
        t => t?.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) ?? string.Empty,
        "Asha Patil",
        "2026-03-01 09:00");

    private static readonly Guid Tipper = Guid.CreateVersion7();
    private static readonly Guid Compactor = Guid.CreateVersion7();

    private static WeighmentReport Report(int slips) => WeighmentReport.From(
        Enumerable.Range(1, slips).Select(i => new WeighmentReportRow(
            Guid.NewGuid(), $"S1/2026/A1/{i:00000}", new DateTimeOffset(2026, 3, 1, 8, 0, 0, TimeSpan.Zero).AddMinutes(i), "MH12AB1234",
            i % 3 == 0 ? Compactor : Tipper, i % 3 == 0 ? "Compactor" : "Tipper", "Plastic bottles", "Ward 12 collection", "Ward 12", "MRF line 1", WeighmentDirection.Inward,
            15_000m + i, 5_000m, 10_000m + i, "Ramesh", i % 7 == 0 ? WeighmentStatus.Cancelled : WeighmentStatus.Completed, null)).ToList());

    private static (int Width, int Height) PngSize(byte[] png) =>
        (BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16, 4)), BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20, 4)));

    /// <summary>Set MRF_SLIP_SAMPLE_DIR (same variable as the slip tests) to a folder to save rendered samples for visual inspection.</summary>
    private static void SaveSample(string name, byte[] bytes)
    {
        if (Environment.GetEnvironmentVariable("MRF_SLIP_SAMPLE_DIR") is { Length: > 0 } dir)
        {
            Directory.CreateDirectory(dir);
            File.WriteAllBytes(Path.Combine(dir, name), bytes);
        }
    }

    [Fact]
    public void Pdf_is_produced_for_a_report()
    {
        var pdf = Renderer.RenderPdf(Report(5), Info);

        Assert.StartsWith("%PDF", Encoding.ASCII.GetString(pdf, 0, 4), StringComparison.Ordinal);
        SaveSample("report.pdf", pdf);
    }

    [Fact]
    public void Pages_are_landscape_a4_images()
    {
        var pages = Renderer.RenderImages(Report(5), Info, dpi: 100);

        var page = Assert.Single(pages);
        SaveSample("report-page.png", Renderer.RenderImages(Report(5), Info, dpi: 110)[0]);
        var (width, height) = PngSize(page);
        Assert.True(width > height, $"expected landscape, got {width}x{height}");
        Assert.InRange(width, 1100, 1200); // A4 landscape at 100 dpi is about 1169 x 827
    }

    [Fact]
    public void A_long_report_runs_over_several_pages()
    {
        var pages = Renderer.RenderImages(Report(300), Info, dpi: 50);

        Assert.True(pages.Count > 1, $"expected several pages, got {pages.Count}");
        SaveSample("report-long-page2.png", Renderer.RenderImages(Report(300), Info, dpi: 80)[1]);
    }

    [Fact]
    public void A_report_with_no_slips_still_renders()
    {
        Assert.NotEmpty(Renderer.RenderImages(Report(0), Info, dpi: 50));
    }
}
