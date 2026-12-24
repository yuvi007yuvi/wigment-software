using Microsoft.EntityFrameworkCore;
using MRF.Weighment.Application.Weighing;
using MRF.Weighment.Domain.Auditing;
using MRF.Weighment.Domain.Common;
using MRF.Weighment.Domain.Weighing;
using MRF.Weighment.LocalDatabase;

namespace MRF.Weighment.Tests.LocalDatabase;

/// <summary>Replacing days of slips with a weighbridge sheet, against a real SQLite database.</summary>
public class SlipImportTests
{
    private static readonly string[] Headings =
        ["Weigh slip no", "Vehicle no", "Customer Name", "Material", "Vehicle Type", "Wt1 ", "Date1", "Time1", "Wt2 ", "Date2", "Time2", "NetWt"];

    private static string[] Row(int number, int day, string time1, string time2, string vehicle = "CH-3238") =>
    [
        $"{number}", vehicle, "URBAN - CIRCLE-01", "SOLID WASTE", "Secondary - Tractor",
        "4000", $"{day:00}/03/2026", time1, "3000", $"{day:00}/03/2026", time2, "1000",
    ];

    /// <summary>One slip on each of 1 to 4 March (10:00 UTC), made the normal way.</summary>
    private static async Task<LocalDbHarness> FourDaysAsync()
    {
        var h = await LocalDbHarness.CreateAsync();
        await h.ProvisionAndSignInAsync();
        for (var day = 1; day <= 4; day++)
        {
            h.Clock.UtcNow = new DateTimeOffset(2026, 3, day, 10, 0, 0, TimeSpan.Zero);
            await h.RunAsync<WeighmentService, WeighmentSummary>(w => w.StartAsync(new StartWeighmentCommand(
                WeighmentDirection.Inward, WeighmentSequence.GrossFirst, $"MH12AB000{day}", h.MaterialId, null, null, null, null,
                new CapturedWeight(9_000m, WeightCaptureMode.Automatic, WasStable: true))));
        }

        h.Clock.UtcNow = new DateTimeOffset(2026, 3, 10, 0, 0, 0, TimeSpan.Zero);
        return h;
    }

    private static Task<List<WeighmentTransaction>> SlipsAsync(LocalDbHarness h) =>
        h.RunAsync<WeighmentDbContext, List<WeighmentTransaction>>(async db =>
            (await db.WeighmentTransactions.ToListAsync()).OrderBy(t => t.CreatedAtUtc).ToList());

    private static readonly IReadOnlyList<string[]> ThreeSlipsForDayTwo =
    [
        Headings,
        Row(1, 2, "11:00", "11:05"),
        Row(2, 2, "12:58", "01:05", "CH3238"),
        Row(3, 2, "01:10", "01:15"),
    ];

    [Fact]
    public void A_day_that_starts_at_twelve_starts_just_after_midnight()
    {
        var slips = SlipSheet.Parse(
            [Headings, Row(1, 2, "12:20", "12:29"), Row(2, 2, "01:43", "01:52"), Row(3, 2, "11:00", "11:05"), Row(4, 2, "01:00", "01:05")],
            new(2026, 3, 2),
            new(2026, 3, 2));

        Assert.Equal(["00:20", "01:43", "11:00", "13:00"], slips.Select(s => s.FirstLocal.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture)));
    }

    [Fact]
    public async Task Preview_reports_the_change_and_touches_nothing()
    {
        await using var h = await FourDaysAsync();
        var before = (await SlipsAsync(h)).Select(t => t.Id).ToList();

        var preview = await h.RunAsync<SlipImportService, SlipImportPreview>(s =>
            s.PreviewAsync(ThreeSlipsForDayTwo, new SlipImportRequest(new(2026, 3, 2), new(2026, 3, 2), null, RenumberLaterSlips: true)));

        Assert.Equal(1, preview.Removed);
        Assert.Equal(3, preview.Added);
        Assert.Equal(2, preview.LaterSlipsRenumbered);
        Assert.Contains("Vehicle: CH3238", preview.NewMasters);
        Assert.Contains("purge_weighment", preview.CloudCleanupSql, StringComparison.Ordinal);
        Assert.Equal(before, (await SlipsAsync(h)).Select(t => t.Id).ToList());
    }

    [Fact]
    public async Task Import_replaces_the_day_and_keeps_the_numbers_in_sequence()
    {
        await using var h = await FourDaysAsync();
        var old = await SlipsAsync(h);

        await h.RunAsync<SlipImportService, SlipImportPreview>(s =>
            s.ImportAsync(ThreeSlipsForDayTwo, new SlipImportRequest(new(2026, 3, 2), new(2026, 3, 2), null, RenumberLaterSlips: true)));

        var now = await SlipsAsync(h);
        Assert.Equal(6, now.Count);
        Assert.DoesNotContain(now, t => t.Id == old[1].Id);
        var sequences = now.Select(t => int.Parse(t.SlipNumber[^5..], System.Globalization.CultureInfo.InvariantCulture)).ToList();
        Assert.Equal([1, 2, 3, 4, 5, 6], sequences);

        // 11 in the morning, then "12:58" to "01:05" crosses noon.
        Assert.Equal(new DateTimeOffset(2026, 3, 2, 11, 0, 0, TimeSpan.Zero), now[1].CreatedAtUtc);
        Assert.Equal(new DateTimeOffset(2026, 3, 2, 12, 58, 0, TimeSpan.Zero), now[2].CreatedAtUtc);
        Assert.Equal(new DateTimeOffset(2026, 3, 2, 13, 5, 0, TimeSpan.Zero), now[2].SecondReading!.CapturedAtUtc);
        Assert.Equal(1_000m, now[1].NetWeight!.Value.Kilograms);
        Assert.Equal(WeighmentStatus.Completed, now[1].Status);

        await h.RunAsync<WeighmentDbContext>(async db =>
        {
            Assert.Equal(1, await db.AuditEntries.CountAsync(a => a.Action == AuditAction.WeighmentDeleted));
            Assert.False(await db.SyncOutbox.AnyAsync(o => o.EntityId == old[1].Id));
            Assert.True(await db.SyncOutbox.AnyAsync(o => o.EntityId == now[1].Id));
            Assert.True(await db.SyncOutbox.AnyAsync(o => o.EntityId == old[3].Id && o.Revision == now[5].Revision));
            Assert.Equal(6, (await db.SlipCounters.SingleAsync()).LastValue);
        });

        // The next slip made at the weighbridge continues the sequence.
        var next = await h.RunAsync<WeighmentService, WeighmentSummary>(w => w.StartAsync(new StartWeighmentCommand(
            WeighmentDirection.Inward, WeighmentSequence.GrossFirst, "MH12AB9999", h.MaterialId, null, null, null, null,
            new CapturedWeight(9_000m, WeightCaptureMode.Automatic, WasStable: true))));
        Assert.EndsWith("00007", next.SlipNumber, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_number_clash_without_renumbering_is_refused_and_nothing_changes()
    {
        await using var h = await FourDaysAsync();
        var before = (await SlipsAsync(h)).Select(t => t.SlipNumber).ToList();

        var ex = await Assert.ThrowsAsync<DomainException>(() => h.RunAsync<SlipImportService, SlipImportPreview>(s =>
            s.ImportAsync(ThreeSlipsForDayTwo, new SlipImportRequest(new(2026, 3, 2), new(2026, 3, 2), null, RenumberLaterSlips: false))));

        Assert.Equal("import.number_clash", ex.Code);
        Assert.Equal(before, (await SlipsAsync(h)).Select(t => t.SlipNumber).ToList());
    }

    [Fact]
    public async Task A_day_that_is_not_in_the_file_is_never_wiped()
    {
        await using var h = await FourDaysAsync();

        var ex = await Assert.ThrowsAsync<DomainException>(() => h.RunAsync<SlipImportService, SlipImportPreview>(s =>
            s.ImportAsync(ThreeSlipsForDayTwo, new SlipImportRequest(new(2026, 3, 2), new(2026, 3, 3), null, RenumberLaterSlips: true))));

        Assert.Equal("import.day_missing", ex.Code);
        Assert.Equal(4, (await SlipsAsync(h)).Count);
    }
}
