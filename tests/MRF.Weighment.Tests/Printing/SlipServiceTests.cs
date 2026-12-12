using Microsoft.EntityFrameworkCore;
using MRF.Weighment.Application.Abstractions;
using MRF.Weighment.Application.Configuration;
using MRF.Weighment.Application.Errors;
using MRF.Weighment.Application.Masters;
using MRF.Weighment.Application.Printing;
using MRF.Weighment.Application.Security;
using MRF.Weighment.Application.Weighing;
using MRF.Weighment.ClientConfiguration;
using MRF.Weighment.Domain.Auditing;
using MRF.Weighment.Domain.Common;
using MRF.Weighment.Domain.Masters;
using MRF.Weighment.Domain.Security;
using MRF.Weighment.Domain.Slips;
using MRF.Weighment.Domain.Weighing;
using MRF.Weighment.LocalDatabase;
using MRF.Weighment.Tests.LocalDatabase;

namespace MRF.Weighment.Tests.Printing;

public class SlipServiceTests
{
    private const string OperatorPassword = "operator-pass-1";

    private static async Task<WeighmentSummary> CompletedAsync(LocalDbHarness h, Guid? partyId = null)
    {
        var start = new StartWeighmentCommand(
            WeighmentDirection.Inward, null, "MH12AB1234", h.MaterialId, partyId, "Ramesh", "+91 98765 43210", "Mixed load",
            new CapturedWeight(24_560m, WeightCaptureMode.Automatic, WasStable: true));
        var open = await h.RunAsync<WeighmentService, WeighmentSummary>(s => s.StartAsync(start));
        h.Clock.Advance(TimeSpan.FromMinutes(42));
        return await h.RunAsync<WeighmentService, WeighmentSummary>(s =>
            s.CompleteAsync(new CompleteWeighmentCommand(open.Id, open.Revision, new CapturedWeight(9_870m, WeightCaptureMode.Manual, false))));
    }

    private static Task<SlipData> PrepareAsync(LocalDbHarness h, Guid id) =>
        h.RunAsync<SlipService, SlipData>(s => s.PrepareAsync(id));

    private static Task RecordAsync(LocalDbHarness h, Guid id, int printNumber, SlipOutput output = SlipOutput.Printer) =>
        h.RunAsync<SlipService>(s => s.RecordPrintAsync(id, printNumber, output, "Test printer"));

    [Fact]
    public async Task Open_weighment_cannot_be_printed()
    {
        await using var h = await LocalDbHarness.CreateAsync();
        await h.ProvisionAndSignInAsync();
        var open = await h.RunAsync<WeighmentService, WeighmentSummary>(s => s.StartAsync(new StartWeighmentCommand(
            WeighmentDirection.Inward, null, "AB12", h.MaterialId, null, null, null, null, new CapturedWeight(10_000m, WeightCaptureMode.Manual, false))));

        var ex = await Assert.ThrowsAsync<DomainException>(() => PrepareAsync(h, open.Id));
        Assert.Equal("slip.not_completed", ex.Code);
    }

    [Fact]
    public async Task First_print_is_original_then_every_print_is_a_duplicate_and_all_are_recorded()
    {
        await using var h = await LocalDbHarness.CreateAsync();
        await h.ProvisionAndSignInAsync();
        var supplier = await h.RunAsync<MasterDataService, PartySummary>(m => m.CreatePartyAsync(new PartyInput("W12", "Ward 12 collection", PartyRoles.Supplier, null, null, null, [])));
        var tx = await CompletedAsync(h, supplier.Id);

        var original = await PrepareAsync(h, tx.Id);
        Assert.Equal(1, original.PrintNumber);
        Assert.Null(original.Watermark);
        Assert.Equal(tx.SlipNumber, original.SlipNumber);
        Assert.Equal("Test Client", original.CompanyName);
        Assert.Equal("Ward 12 collection", original.PartyName);
        Assert.Equal("Supplier", original.PartyLabel);
        Assert.Equal("24560 kg", original.Gross.Weight);
        Assert.Equal("Indicator", original.Gross.CaptureMode);
        Assert.Equal("9870 kg", original.Tare.Weight);
        Assert.Equal("Manual", original.Tare.CaptureMode);
        Assert.Equal("14690 kg", original.NetWeight);
        Assert.Equal("First Admin", original.Tare.Operator);

        await RecordAsync(h, tx.Id, original.PrintNumber);

        var duplicate = await PrepareAsync(h, tx.Id);
        Assert.Equal(2, duplicate.PrintNumber);
        Assert.Equal("DUPLICATE", duplicate.Watermark);
        await RecordAsync(h, tx.Id, duplicate.PrintNumber, SlipOutput.Pdf);

        await h.RunAsync<WeighmentDbContext>(async db =>
        {
            var prints = await db.SlipPrints.OrderBy(p => p.PrintNumber).ToListAsync();
            Assert.Equal([1, 2], prints.Select(p => p.PrintNumber));
            Assert.Equal([SlipOutput.Printer, SlipOutput.Pdf], prints.Select(p => p.Output));
            Assert.Equal(
                [AuditAction.SlipPrinted, AuditAction.SlipReprinted],
                await db.AuditEntries.Where(a => a.EntityType == SlipService.EntityType).OrderBy(a => a.OccurredAtUtc).Select(a => a.Action).ToListAsync());
            Assert.Equal(2, await db.SyncOutbox.CountAsync(o => o.EntityType == SlipService.EntityType));

            // Print history is append-only at the database level too.
            await Assert.ThrowsAnyAsync<Exception>(() => db.Database.ExecuteSqlRawAsync("DELETE FROM slip_prints"));
        });
    }

    [Fact]
    public async Task Delete_all_slips_clears_them_and_restarts_plain_numbering_at_1()
    {
        await using var h = await LocalDbHarness.CreateAsync();
        var identity = await h.ProvisionAsync();
        await h.SignInAsync(LocalDbHarness.AdminUsername, LocalDbHarness.AdminPassword);
        var first = await CompletedAsync(h);
        await RecordAsync(h, first.Id, 1);

        var removed = await h.RunAsync<SlipResetService, int>(s => s.DeleteAllAndRestartAsync(identity.SiteId));
        Assert.Equal(1, removed);

        await h.RunAsync<WeighmentDbContext>(async db =>
        {
            Assert.Empty(await db.WeighmentTransactions.ToListAsync());
            Assert.Empty(await db.SlipPrints.ToListAsync());
            Assert.Empty(await db.SlipCounters.ToListAsync());
            Assert.Equal(0, await db.SyncOutbox.CountAsync(o => o.EntityType == SlipService.EntityType));
        });

        var next = await CompletedAsync(h);
        Assert.Equal("1", next.SlipNumber);

        // The append-only protection is back in force.
        await h.RunAsync<WeighmentDbContext>(db =>
            Assert.ThrowsAnyAsync<Exception>(() => db.Database.ExecuteSqlRawAsync("DELETE FROM weighment_transactions")));
    }

    [Fact]
    public async Task Operator_can_print_the_original_but_not_a_reprint()
    {
        await using var h = await LocalDbHarness.CreateAsync();
        await h.ProvisionAndSignInAsync();
        await h.RunAsync<UserManagementService, UserSummary>(u => u.CreateAsync(new CreateUserCommand("op1", "Operator One", UserRole.Operator, [], OperatorPassword)));
        await h.SignInAsync("op1", OperatorPassword);
        var tx = await CompletedAsync(h);

        var original = await PrepareAsync(h, tx.Id);
        Assert.Equal("Operator One", original.PrintedBy);
        await RecordAsync(h, tx.Id, 1);

        var ex = await Assert.ThrowsAsync<AccessDeniedException>(() => PrepareAsync(h, tx.Id));
        Assert.Contains("already been printed", ex.Message, StringComparison.Ordinal);
        await Assert.ThrowsAsync<AccessDeniedException>(() => RecordAsync(h, tx.Id, 2));
    }

    [Fact]
    public async Task Operator_can_turn_manual_entry_on_and_off_with_the_shortcut()
    {
        await using var h = await LocalDbHarness.CreateAsync();
        var identity = await h.ProvisionAsync();
        await h.SignInAsync(LocalDbHarness.AdminUsername, LocalDbHarness.AdminPassword);
        await h.RunAsync<UserManagementService, UserSummary>(u => u.CreateAsync(new CreateUserCommand("op1", "Operator One", UserRole.Operator, [], OperatorPassword)));
        await h.SignInAsync("op1", OperatorPassword);

        await h.RunAsync<ConfigurationService, ClientConfigurationProfile>(c => c.SetSiteManualEntryAsync(identity.SiteId, false));
        var off = await h.RunAsync<ConfigurationService, EffectiveConfiguration>(c => c.GetEffectiveAsync(identity.SiteId));
        Assert.False(off.Weighment.ManualEntryAllowed);

        await h.RunAsync<ConfigurationService, ClientConfigurationProfile>(c => c.SetSiteManualEntryAsync(identity.SiteId, true));
        var on = await h.RunAsync<ConfigurationService, EffectiveConfiguration>(c => c.GetEffectiveAsync(identity.SiteId));
        Assert.True(on.Weighment.ManualEntryAllowed);
    }

    [Fact]
    public async Task Stale_preview_cannot_be_recorded_as_the_original()
    {
        await using var h = await LocalDbHarness.CreateAsync();
        await h.ProvisionAndSignInAsync();
        var tx = await CompletedAsync(h);

        var previewA = await PrepareAsync(h, tx.Id);
        var previewB = await PrepareAsync(h, tx.Id);
        await RecordAsync(h, tx.Id, previewA.PrintNumber);

        // B still shows "original" but A printed first: B must re-preview as a duplicate.
        await Assert.ThrowsAsync<ConcurrencyException>(() => RecordAsync(h, tx.Id, previewB.PrintNumber));
    }

    [Fact]
    public async Task Cancelled_weighment_prints_marked_cancelled_and_needs_reprint_permission()
    {
        await using var h = await LocalDbHarness.CreateAsync();
        await h.ProvisionAndSignInAsync();
        var tx = await CompletedAsync(h);
        await h.RunAsync<WeighmentService, WeighmentSummary>(s => s.CancelAsync(new CancelWeighmentCommand(tx.Id, tx.Revision, "Wrong vehicle")));

        var slip = await PrepareAsync(h, tx.Id);
        Assert.Equal(SlipService.CancelledWatermark, slip.Watermark);
        Assert.Equal("Cancelled: Wrong vehicle", slip.Remarks);

        await h.RunAsync<UserManagementService, UserSummary>(u => u.CreateAsync(new CreateUserCommand("op1", "Op", UserRole.Operator, [], OperatorPassword)));
        await h.SignInAsync("op1", OperatorPassword);
        await Assert.ThrowsAsync<AccessDeniedException>(() => PrepareAsync(h, tx.Id));
    }

    [Fact]
    public async Task Slip_uses_site_display_settings_and_template()
    {
        await using var h = await LocalDbHarness.CreateAsync();
        await h.ProvisionAndSignInAsync();
        var profile = await h.RunAsync<ConfigurationService, ClientConfigurationProfile>(c => c.GetProfileAsync());
        await h.RunAsync<ConfigurationService, ClientConfigurationProfile>(c => c.UpdateDefaultsAsync(
            profile.Defaults with
            {
                General = profile.Defaults.General with { WeightUnit = WeightUnit.Tonne, WeightDecimals = 3 },
                Slip = profile.Defaults.Slip with { Layout = SlipLayout.Thermal80mm, Title = "GATE PASS", SignatureLabels = ["Weighbridge in-charge"] },
            },
            profile.Revision,
            null));
        var tx = await CompletedAsync(h);

        var slip = await PrepareAsync(h, tx.Id);
        Assert.Equal("14.690 MT", slip.NetWeight);
        Assert.Equal("24.560 MT", slip.Gross.Weight);
        Assert.Equal(SlipLayout.Thermal80mm, slip.Template.Layout);
        Assert.Equal("GATE PASS", slip.Template.Title);
        Assert.Equal(["Weighbridge in-charge"], slip.Template.SignatureLabels.ToArray());
    }

    [Fact]
    public async Task Slip_template_settings_are_validated()
    {
        static IReadOnlyList<string> Codes(SlipSettings slip) =>
            ConfigurationValidator.Validate(
                ClientConfigurationProfile.CreateDefault(Guid.CreateVersion7()).WithDefaults(new ConfigurationSections { Slip = slip }).ResolveFor(Guid.Empty),
                new SiteValidationContext(Guid.Empty, "S", 1)).Select(i => i.Code).ToList();

        Assert.Empty(Codes(new SlipSettings()));
        var codes = Codes(new SlipSettings { Title = "", CopiesPerPrint = 5, ReprintWatermark = "", SignatureLabels = ["a", "b", "c", "d", "e"] });
        Assert.Contains("slip.title", codes);
        Assert.Contains("slip.copies", codes);
        Assert.Contains("slip.watermark", codes);
        Assert.Contains("slip.signature_count", codes);
        await Task.CompletedTask;
    }
}
