using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using MRF.Weighment.Application.Abstractions;
using MRF.Weighment.Application.Printing;
using MRF.Weighment.Application.Weighing;
using MRF.Weighment.Domain.Auditing;
using MRF.Weighment.Domain.Common;
using MRF.Weighment.Domain.Security;
using MRF.Weighment.Domain.Slips;
using MRF.Weighment.Domain.Weighing;
using MRF.Weighment.LocalDatabase;

namespace MRF.Weighment.Tests.LocalDatabase;

/// <summary>
/// Slip corrections ordered from the web portal, applied on the PC against a real SQLite database
/// (so the delete triggers are the real ones).
/// </summary>
public class RemoteWeighmentCommandTests
{
    private static async Task<(InstallationIdentity Identity, WeighmentSummary Slip)> SlipAsync(LocalDbHarness h, bool complete = true)
    {
        var identity = await h.ProvisionAsync();
        await h.SignInAsync(LocalDbHarness.AdminUsername, LocalDbHarness.AdminPassword);
        var opened = await h.RunAsync<WeighmentService, WeighmentSummary>(w => w.StartAsync(new StartWeighmentCommand(
            WeighmentDirection.Inward, WeighmentSequence.GrossFirst, "MH12AB1234", h.MaterialId, null, "Ramesh", "9000011111", "first note",
            new CapturedWeight(12_000m, WeightCaptureMode.Automatic, WasStable: true))));
        if (!complete)
        {
            return (identity, opened);
        }

        var done = await h.RunAsync<WeighmentService, WeighmentSummary>(w => w.CompleteAsync(
            new CompleteWeighmentCommand(opened.Id, opened.Revision, new CapturedWeight(7_000m, WeightCaptureMode.Automatic, WasStable: true))));
        return (identity, done);
    }

    private static RemoteWeighmentCommand Edit(WeighmentSummary slip, Dictionary<string, string?> changes, string reason = "Driver name was wrong", int? revision = null) =>
        new(Guid.NewGuid(), RemoteWeighmentCommandHandler.EditKind, slip.Id, revision ?? slip.Revision, reason, "maria", changes);

    private static RemoteWeighmentCommand Delete(WeighmentSummary slip, string reason = "Entered by mistake", int? revision = null) =>
        new(Guid.NewGuid(), RemoteWeighmentCommandHandler.DeleteKind, slip.Id, revision ?? slip.Revision, reason, "maria", new Dictionary<string, string?>());

    private static Task<string> ApplyAsync(LocalDbHarness h, InstallationIdentity identity, RemoteWeighmentCommand command) =>
        h.RunAsync<RemoteWeighmentCommandHandler, string>(x => x.ApplyAsync(identity.ClientId, identity.SiteId, identity.InstallationId, command));

    [Fact]
    public async Task An_edit_changes_details_and_weights_and_is_audited_and_queued_for_upload()
    {
        await using var h = await LocalDbHarness.CreateAsync();
        var (identity, slip) = await SlipAsync(h);
        var command = Edit(slip, new()
        {
            ["vehicleNumber"] = "up 85 cd 9999",
            ["driverName"] = "Suresh",
            ["remarks"] = null,        // cleared
            ["grossKg"] = "12500.5",   // changed
            ["tareKg"] = "7000",       // same as before: stays the original indicator reading
        });

        var result = await ApplyAsync(h, identity, command);

        Assert.Contains("updated", result, StringComparison.Ordinal);
        await h.RunAsync<WeighmentDbContext>(async db =>
        {
            var t = await db.WeighmentTransactions.SingleAsync();
            Assert.Equal("UP85CD9999", t.VehicleNumber.Value);
            Assert.Equal("Suresh", t.DriverName);
            Assert.Null(t.Remarks);
            Assert.Equal(12_500.5m, t.GrossReading!.Weight.Kilograms);
            Assert.Equal(WeightCaptureMode.Manual, t.GrossReading.Mode);
            Assert.Equal(WellKnownUsers.CloudSync, t.GrossReading.CapturedByUserId);
            Assert.Equal(7_000m, t.TareReading!.Weight.Kilograms);
            Assert.Equal(WeightCaptureMode.Automatic, t.TareReading.Mode);
            Assert.Equal(5_500.5m, t.NetWeight!.Value.Kilograms);
            Assert.Equal(slip.Revision + 1, t.Revision);
            Assert.Equal(slip.SlipNumber, t.SlipNumber); // the slip number never changes

            var audit = await db.AuditEntries.SingleAsync(a => a.Action == AuditAction.WeighmentAmended);
            Assert.Equal(WellKnownUsers.CloudSync, audit.UserId);
            Assert.StartsWith(RemoteWeighmentCommandHandler.ReasonFor(command.CommandId), audit.Reason, StringComparison.Ordinal);
            Assert.Contains("maria", audit.Reason, StringComparison.Ordinal);
            Assert.Contains("Driver name was wrong", audit.Reason, StringComparison.Ordinal);
            Assert.Contains("MH12AB1234", audit.PreviousValue, StringComparison.Ordinal);
            Assert.Contains("UP85CD9999", audit.NewValue, StringComparison.Ordinal);
            Assert.True(await db.SyncOutbox.AnyAsync(o => o.EntityId == t.Id && o.Revision == t.Revision));
        });
    }

    [Fact]
    public async Task A_vehicle_number_that_matches_a_registered_vehicle_is_linked_to_it()
    {
        await using var h = await LocalDbHarness.CreateAsync();
        var (identity, slip) = await SlipAsync(h);
        var type = await h.RunAsync<MRF.Weighment.Application.Masters.FleetService, MRF.Weighment.Application.Masters.VehicleTypeSummary>(f => f.SaveVehicleTypeAsync(null, 0, "TIPPER", "Tipper", 6_500m));
        var vehicle = await h.RunAsync<MRF.Weighment.Application.Masters.FleetService, MRF.Weighment.Application.Masters.VehicleSummary>(
            f => f.SaveVehicleAsync(null, 0, new MRF.Weighment.Application.Masters.VehicleInput("UP85CD9999", type.Id, null, null, null, null)));

        await ApplyAsync(h, identity, Edit(slip, new() { ["vehicleNumber"] = "UP-85-CD-9999" }));

        var t = await h.RunAsync<WeighmentDbContext, WeighmentTransaction>(db => db.WeighmentTransactions.SingleAsync());
        Assert.Equal(vehicle.Id, t.VehicleId);
        Assert.Equal("UP85CD9999", t.VehicleNumber.Value);
    }

    [Fact]
    public async Task An_edit_is_refused_when_the_slip_changed_on_the_pc_after_it_was_opened()
    {
        await using var h = await LocalDbHarness.CreateAsync();
        var (identity, slip) = await SlipAsync(h);

        var ex = await Assert.ThrowsAsync<DomainException>(() => ApplyAsync(h, identity, Edit(slip, new() { ["driverName"] = "Suresh" }, revision: slip.Revision - 1)));

        Assert.Equal("remote.slip_changed", ex.Code);
        await h.RunAsync<WeighmentDbContext>(async db =>
        {
            Assert.Equal("Ramesh", (await db.WeighmentTransactions.SingleAsync()).DriverName);
            Assert.False(await db.AuditEntries.AnyAsync(a => a.Action == AuditAction.WeighmentAmended));
        });
    }

    [Fact]
    public async Task An_edit_that_makes_gross_less_than_tare_is_refused_and_changes_nothing()
    {
        await using var h = await LocalDbHarness.CreateAsync();
        var (identity, slip) = await SlipAsync(h);

        var ex = await Assert.ThrowsAsync<DomainException>(() => ApplyAsync(h, identity, Edit(slip, new() { ["driverName"] = "Suresh", ["grossKg"] = "6000" })));

        Assert.Equal("weighment.gross_less_than_tare", ex.Code);
        var t = await h.RunAsync<WeighmentDbContext, WeighmentTransaction>(db => db.WeighmentTransactions.AsNoTracking().SingleAsync());
        Assert.Equal(12_000m, t.GrossReading!.Weight.Kilograms);
        Assert.Equal("Ramesh", t.DriverName);
        Assert.Equal(slip.Revision, t.Revision);
    }

    [Fact]
    public async Task A_weight_that_was_never_captured_cannot_be_edited_on_an_open_slip()
    {
        await using var h = await LocalDbHarness.CreateAsync();
        var (identity, slip) = await SlipAsync(h, complete: false);

        var ex = await Assert.ThrowsAsync<DomainException>(() => ApplyAsync(h, identity, Edit(slip, new() { ["tareKg"] = "7000" })));
        Assert.Equal("weighment.reading_missing", ex.Code);

        // The first weight of an open slip can be corrected.
        await ApplyAsync(h, identity, Edit(slip, new() { ["grossKg"] = "12100" }));
        var t = await h.RunAsync<WeighmentDbContext, WeighmentTransaction>(db => db.WeighmentTransactions.AsNoTracking().SingleAsync());
        Assert.Equal(12_100m, t.GrossReading!.Weight.Kilograms);
        Assert.Equal(WeighmentStatus.Open, t.Status);
    }

    [Fact]
    public async Task A_cancelled_slip_cannot_be_edited()
    {
        await using var h = await LocalDbHarness.CreateAsync();
        var (identity, slip) = await SlipAsync(h);
        var cancelled = await h.RunAsync<WeighmentService, WeighmentSummary>(w => w.CancelAsync(new CancelWeighmentCommand(slip.Id, slip.Revision, "Wrong vehicle")));

        var ex = await Assert.ThrowsAsync<DomainException>(() => ApplyAsync(h, identity, Edit(cancelled, new() { ["driverName"] = "Suresh" })));

        Assert.Equal("weighment.amend_cancelled", ex.Code);
    }

    [Theory]
    [InlineData("remote.field_unknown", "slipNumber", "S/9999")]
    [InlineData("weight.negative", "grossKg", "-5")]
    [InlineData("remote.weight_invalid", "tareKg", "abc")]
    [InlineData("weight.precision", "grossKg", "12000.1234")]
    [InlineData("remote.id_invalid", "partyId", "not-a-guid")]
    [InlineData("weighment.party_unavailable", "partyId", "5b0b3c1e-aaaa-4bbb-8ccc-123456789abc")]
    [InlineData("remote.material_required", "materialId", "")]
    [InlineData("vehicle.length", "vehicleNumber", "A")]
    public async Task Bad_edits_are_refused_with_a_clear_reason(string code, string field, string value)
    {
        await using var h = await LocalDbHarness.CreateAsync();
        var (identity, slip) = await SlipAsync(h);

        var ex = await Assert.ThrowsAsync<DomainException>(() => ApplyAsync(h, identity, Edit(slip, new() { [field] = value })));

        Assert.Equal(code, ex.Code);
        Assert.Equal(slip.Revision, (await h.RunAsync<WeighmentDbContext, WeighmentTransaction>(db => db.WeighmentTransactions.AsNoTracking().SingleAsync())).Revision);
    }

    [Fact]
    public async Task A_request_needs_a_reason_and_at_least_one_change()
    {
        await using var h = await LocalDbHarness.CreateAsync();
        var (identity, slip) = await SlipAsync(h);

        var noReason = await Assert.ThrowsAsync<DomainException>(() => ApplyAsync(h, identity, Edit(slip, new() { ["driverName"] = "X" }, reason: "  ")));
        var noChange = await Assert.ThrowsAsync<DomainException>(() => ApplyAsync(h, identity, Edit(slip, new())));

        Assert.Equal("remote.reason_required", noReason.Code);
        Assert.Equal("remote.nothing_to_change", noChange.Code);
    }

    [Fact]
    public async Task A_delete_removes_the_slip_and_its_prints_but_keeps_an_audit_entry_with_the_whole_slip()
    {
        await using var h = await LocalDbHarness.CreateAsync();
        var (identity, slip) = await SlipAsync(h);
        await h.RunAsync<SlipService>(s => s.RecordPrintAsync(slip.Id, 1, SlipOutput.Pdf, null));
        await h.RunAsync<SlipService>(s => s.RecordPrintAsync(slip.Id, 2, SlipOutput.Pdf, null));
        var command = Delete(slip);

        var result = await ApplyAsync(h, identity, command);

        Assert.Contains("deleted", result, StringComparison.Ordinal);
        await h.RunAsync<WeighmentDbContext>(async db =>
        {
            Assert.Empty(await db.WeighmentTransactions.ToListAsync());
            Assert.Empty(await db.SlipPrints.ToListAsync());

            var audit = await db.AuditEntries.SingleAsync(a => a.Action == AuditAction.WeighmentDeleted);
            Assert.Equal(WellKnownUsers.CloudSync, audit.UserId);
            Assert.Equal(slip.Id, audit.EntityId);
            Assert.StartsWith(RemoteWeighmentCommandHandler.ReasonFor(command.CommandId), audit.Reason, StringComparison.Ordinal);
            Assert.Contains("Entered by mistake", audit.Reason, StringComparison.Ordinal);
            Assert.Contains("MH12AB1234", audit.PreviousValue, StringComparison.Ordinal);
            Assert.Contains("12000", audit.PreviousValue, StringComparison.Ordinal);
            Assert.Null(audit.NewValue);

            // The history of the slip stays: it was created and completed before it was deleted.
            Assert.True(await db.AuditEntries.AnyAsync(a => a.Action == AuditAction.WeighmentCreated && a.EntityId == slip.Id));
            Assert.True(await db.AuditEntries.AnyAsync(a => a.Action == AuditAction.WeighmentCompleted && a.EntityId == slip.Id));

            // The permission to delete lasted only as long as the delete itself.
            Assert.Equal(0, await db.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS Value FROM purge_authorisations").SingleAsync());
        });
    }

    [Fact]
    public async Task A_delete_also_drops_the_uploads_still_waiting_for_that_slip_but_not_for_other_slips()
    {
        await using var h = await LocalDbHarness.CreateAsync();
        var (identity, slip) = await SlipAsync(h);
        await h.RunAsync<SlipService>(s => s.RecordPrintAsync(slip.Id, 1, SlipOutput.Pdf, null));
        var other = await h.RunAsync<WeighmentService, WeighmentSummary>(w => w.StartAsync(new StartWeighmentCommand(
            WeighmentDirection.Inward, WeighmentSequence.GrossFirst, "GJ01XY0001", h.MaterialId, null, null, null, null,
            new CapturedWeight(9_000m, WeightCaptureMode.Automatic, WasStable: true))));

        // An upload that already failed once and is waiting to be retried.
        await h.RunAsync<WeighmentDbContext>(async db =>
        {
            var waiting = await db.SyncOutbox.Where(o => o.EntityId == slip.Id).ToListAsync();
            Assert.NotEmpty(waiting);
            var printIds = await db.SlipPrints.Select(p => p.Id).ToListAsync();
            Assert.True(await db.SyncOutbox.AnyAsync(o => printIds.Contains(o.EntityId)), "the print should be queued for upload");
            db.Add(new SyncDeliveryRecord { OutboxId = waiting[0].Id, Attempts = 3, LastError = "offline", NextAttemptAtUtc = DateTimeOffset.UtcNow.AddHours(1) });
            await db.SaveChangesAsync();
        });

        await ApplyAsync(h, identity, Delete(slip));

        await h.RunAsync<WeighmentDbContext>(async db =>
        {
            Assert.False(await db.SyncOutbox.AnyAsync(o => o.EntityId == slip.Id), "nothing may stay queued for the deleted slip");
            Assert.Empty(await db.SyncDeliveries.ToListAsync());
            Assert.True(await db.SyncOutbox.AnyAsync(o => o.EntityId == other.Id), "another slip's uploads must stay");

            // Only the deleted slip's prints went; the audit entries (also queued by id of their own) are unaffected.
            Assert.Empty(await db.SlipPrints.ToListAsync());
        });
    }

    [Fact]
    public async Task A_delete_of_a_slip_that_changed_is_refused_and_the_slip_stays()
    {
        await using var h = await LocalDbHarness.CreateAsync();
        var (identity, slip) = await SlipAsync(h);

        var ex = await Assert.ThrowsAsync<DomainException>(() => ApplyAsync(h, identity, Delete(slip, revision: slip.Revision + 3)));

        Assert.Equal("remote.slip_changed", ex.Code);
        await h.RunAsync<WeighmentDbContext>(async db =>
        {
            Assert.Single(await db.WeighmentTransactions.ToListAsync());
            Assert.False(await db.AuditEntries.AnyAsync(a => a.Action == AuditAction.WeighmentDeleted));
        });
    }

    [Fact]
    public async Task A_delete_for_a_slip_that_is_already_gone_is_reported()
    {
        await using var h = await LocalDbHarness.CreateAsync();
        var (identity, slip) = await SlipAsync(h);
        await ApplyAsync(h, identity, Delete(slip));

        var ex = await Assert.ThrowsAsync<DomainException>(() => ApplyAsync(h, identity, Delete(slip)));

        Assert.Equal("remote.slip_not_found", ex.Code);
    }

    [Fact]
    public async Task Everything_else_still_cannot_delete_a_slip_or_its_prints()
    {
        await using var h = await LocalDbHarness.CreateAsync();
        var (_, slip) = await SlipAsync(h);
        await h.RunAsync<SlipService>(s => s.RecordPrintAsync(slip.Id, 1, SlipOutput.Pdf, null));

        await h.RunAsync<WeighmentDbContext>(async db =>
        {
            // Plain SQL, no authorisation.
            await Assert.ThrowsAsync<SqliteException>(() => db.Database.ExecuteSqlRawAsync("DELETE FROM weighment_transactions"));
            await Assert.ThrowsAsync<SqliteException>(() => db.Database.ExecuteSqlRawAsync("DELETE FROM slip_prints"));

            // An authorisation for some other slip does not open this one.
            await db.Database.ExecuteSqlRawAsync("INSERT INTO purge_authorisations (entity_id) VALUES ('11111111-2222-3333-4444-555555555555')");
            await Assert.ThrowsAsync<SqliteException>(() => db.Database.ExecuteSqlRawAsync("DELETE FROM weighment_transactions"));
            await Assert.ThrowsAsync<SqliteException>(() => db.Database.ExecuteSqlRawAsync("DELETE FROM slip_prints"));

            // The application's own guard is unchanged: a tracked delete is refused too.
            var tracked = await db.WeighmentTransactions.SingleAsync();
            db.WeighmentTransactions.Remove(tracked);
            await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync());
        });

        await h.RunAsync<WeighmentDbContext>(async db =>
        {
            Assert.Single(await db.WeighmentTransactions.ToListAsync());
            Assert.Single(await db.SlipPrints.ToListAsync());
        });
    }
}
