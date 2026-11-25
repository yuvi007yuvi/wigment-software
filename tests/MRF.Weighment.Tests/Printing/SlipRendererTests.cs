using System.Buffers.Binary;
using System.Text;
using MRF.Weighment.Application.Printing;
using MRF.Weighment.ClientConfiguration;
using MRF.Weighment.Printing;

namespace MRF.Weighment.Tests.Printing;

public class SlipRendererTests
{
    /// <summary>Set to a folder path to save rendered samples for visual inspection.</summary>
    private const string SampleDirVariable = "MRF_SLIP_SAMPLE_DIR";

    private static readonly SlipRenderer Renderer = new(QuestPdfLicense.Community);

    internal static SlipData Sample(SlipSettings? template = null, string? watermark = null, int printNumber = 1) => new(
        template ?? new SlipSettings(),
        "Sample Recycling Pvt Ltd",
        "Plot 12, Industrial Area, Pune, MH, 411001",
        "+91 20 1234 5678  ·  ops@example.com",
        TinyPng,
        "Main MRF (S1)",
        "S1/2026/A1/00042",
        "Inward",
        "MH12AB1234",
        "PET bottles",
        "Supplier",
        "Ward 12 collection",
        "Ramesh",
        "+91 98765 43210",
        "Mixed load, wet",
        new SlipWeightLine("Gross", "24560 kg", "25-11-2026 09:12:05", "Indicator", "Asha Patil"),
        new SlipWeightLine("Tare", "9870 kg", "25-11-2026 09:54:31", "Manual", "Asha Patil"),
        "14690 kg",
        watermark,
        printNumber,
        "25-11-2026 09:55:02",
        "Asha Patil");

    // 2x2 red PNG, a valid image to exercise the logo path.
    private static readonly byte[] TinyPng = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAIAAAACCAIAAAD91JpzAAAAFklEQVR4nGP4z8DAwMDAxMDAwMDAAAANBwEB4iCQZQAAAABJRU5ErkJggg==");

    private static (int Width, int Height) PngSize(byte[] png) =>
        (BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16, 4)), BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20, 4)));

    private static void SaveSample(string name, byte[] bytes)
    {
        if (Environment.GetEnvironmentVariable(SampleDirVariable) is { Length: > 0 } dir)
        {
            Directory.CreateDirectory(dir);
            File.WriteAllBytes(Path.Combine(dir, name), bytes);
        }
    }

    [Fact]
    public void A4_slip_renders_as_pdf_and_one_a4_page()
    {
        var slip = Sample();
        var pdf = Renderer.RenderPdf(slip);
        Assert.Equal("%PDF", Encoding.ASCII.GetString(pdf, 0, 4));
        SaveSample("a4-original.pdf", pdf);

        var pages = Renderer.RenderImages(slip, dpi: 72);
        var page = Assert.Single(pages);
        var (w, h) = PngSize(page);
        Assert.InRange(w, 594, 596);   // 210 mm at 72 dpi
        Assert.InRange(h, 841, 843);   // 297 mm at 72 dpi
        SaveSample("a4-original.png", Renderer.RenderImages(slip, dpi: 110)[0]);
    }

    [Fact]
    public void Duplicate_renders_with_watermark_and_is_different_from_original()
    {
        var original = Renderer.RenderImages(Sample(), dpi: 72)[0];
        var duplicate = Renderer.RenderImages(Sample(watermark: "DUPLICATE", printNumber: 2), dpi: 72)[0];
        Assert.NotEqual(original, duplicate);
        SaveSample("a4-duplicate.png", Renderer.RenderImages(Sample(watermark: "DUPLICATE", printNumber: 2), dpi: 110)[0]);
    }

    [Theory]
    [InlineData(SlipLayout.Thermal80mm, 80)]
    [InlineData(SlipLayout.Thermal58mm, 58)]
    public void Thermal_slip_is_continuous_at_the_paper_width(SlipLayout layout, int widthMm)
    {
        var slip = Sample(new SlipSettings { Layout = layout });
        var pages = Renderer.RenderImages(slip, SlipRenderer.ThermalPrintDpi);
        var (w, h) = PngSize(Assert.Single(pages));

        var expectedWidth = widthMm / 25.4 * SlipRenderer.ThermalPrintDpi;
        Assert.InRange(w, expectedWidth - 2, expectedWidth + 2);
        Assert.True(h > w, "A thermal slip is a long continuous strip.");
        SaveSample($"thermal-{widthMm}mm-duplicate.png", Renderer.RenderImages(Sample(new SlipSettings { Layout = layout }, "DUPLICATE", 2), SlipRenderer.ThermalPrintDpi)[0]);
    }

    [Fact]
    public void Copies_per_print_produce_one_page_per_copy()
    {
        var slip = Sample(new SlipSettings { CopiesPerPrint = 2 });
        Assert.Equal(2, Renderer.RenderImages(slip, dpi: 72).Count);
    }

    [Fact]
    public void Template_without_optional_sections_still_renders()
    {
        var slip = Sample(new SlipSettings { ShowLogo = false, ShowParty = false, ShowDriver = false, ShowRemarks = false, ShowCaptureMode = false, SignatureLabels = [], FooterText = "Subject to verification." })
            with { CompanyLogo = ReadOnlyMemory<byte>.Empty, PartyName = null, DriverName = null, DriverMobile = null, Remarks = null, CompanyContact = null };
        Assert.Single(Renderer.RenderImages(slip, dpi: 72));
        Assert.Equal("%PDF", Encoding.ASCII.GetString(Renderer.RenderPdf(slip), 0, 4));
    }
}
