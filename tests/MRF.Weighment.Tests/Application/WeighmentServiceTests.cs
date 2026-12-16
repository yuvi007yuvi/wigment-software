using MRF.Weighment.Application.Abstractions;
using MRF.Weighment.Application.Errors;
using MRF.Weighment.Application.Weighing;
using MRF.Weighment.Domain.Auditing;
using MRF.Weighment.Domain.Common;
using MRF.Weighment.Domain.Configuration;
using MRF.Weighment.Domain.Masters;
using MRF.Weighment.Domain.Security;
using MRF.Weighment.Domain.Slips;
using MRF.Weighment.Domain.Weighing;
using MRF.Weighment.Tests.Fakes;

namespace MRF.Weighment.Tests.Application;

public class WeighmentServiceTests
{
    private readonly FakeClock _clock = new();
    private readonly InMemoryStore _store = new();
    private readonly FakeRulesProvider _rules = new();
    private FakeSession _session = new(UserRole.Operator);

    private WeighmentService CreateService() => new(
        _session,
        _store,
        _store,
        new FakeSlipNumberAllocator(
            new SlipNumberFormat("{PREFIX}/{YYYY}/{INST}/{SEQ:5}", SequenceResetPolicy.Yearly),
            new SlipNumberContext("MRF", "S1", "A1", default)),
        _rules,
        _store,
        _store,
        _store,
        _clock);

    private static StartWeighmentCommand Start(
        decimal kg,
        string vehicle = "AB12CD3456",
        WeighmentSequence? sequence = null,
        WeightCaptureMode mode = WeightCaptureMode.Manual,
        bool stable = false) =>
        new(WeighmentDirection.Inward, sequence, vehicle, Guid.CreateVersion7(), null, null, null, null, new CapturedWeight(kg, mode, stable));

    [Fact]
    public async Task Full_gross_first_weighment_is_saved_audited_and_queued_for_sync()
    {
        var service = CreateService();

        var opened = await service.StartAsync(Start(24_000m));
        _clock.Advance(TimeSpan.FromMinutes(40));
        var done = await service.CompleteAsync(new CompleteWeighmentCommand(opened.Id, opened.Revision, new CapturedWeight(8_000m, WeightCaptureMode.Manual, false)));

        Assert.Equal("MRF/2026/A1/00001", opened.SlipNumber);
        Assert.Equal(WeighmentStatus.Completed, done.Status);
        Assert.Equal(16_000m, done.NetKg);

        var tx = Assert.Single(_store.Transactions);
        Assert.Equal(_session.ClientId, tx.ClientId);
        Assert.Equal(_session.SiteId, tx.SiteId);
        Assert.Equal(_session.InstallationId, tx.InstallationId);

        Assert.Equal([AuditAction.WeighmentCreated, AuditAction.WeighmentCompleted], _store.Audit.Select(a => a.Action));
        Assert.All(_store.Audit, a => Assert.Equal(_session.UserId, a.UserId));
        Assert.Null(_store.Audit[0].PreviousValue);
        Assert.NotNull(_store.Audit[1].PreviousValue);

        Assert.Equal([1, 2], _store.Outbox.Select(o => o.Revision));
        Assert.All(_store.Outbox, o => Assert.Equal(tx.Id, o.EntityId));
    }

    [Fact]
    public async Task Second_weight_completes_even_if_pc_clock_was_set_back_after_the_first()
    {
        var service = CreateService();
        var opened = await service.StartAsync(Start(5_820m));
        var firstAt = _clock.UtcNow;

        // Operator (or Windows) corrects the PC clock backwards by a couple of hours.
        _clock.Advance(TimeSpan.FromHours(-2.5));
        var done = await service.CompleteAsync(new CompleteWeighmentCommand(opened.Id, opened.Revision, new CapturedWeight(3_190m, WeightCaptureMode.Manual, false)));

        Assert.Equal(WeighmentStatus.Completed, done.Status);
        Assert.Equal(5_820m, done.GrossKg);
        Assert.Equal(3_190m, done.TareKg);
        Assert.Equal(2_630m, done.NetKg);

        // The second reading is never stamped before the first.
        var tx = Assert.Single(_store.Transactions);
        Assert.Equal(firstAt, tx.SecondReading!.CapturedAtUtc);
    }

    [Fact]
    public async Task Tare_first_weighment_computes_net()
    {
        var service = CreateService();
        var opened = await service.StartAsync(Start(9_000m, sequence: WeighmentSequence.TareFirst));
        var done = await service.CompleteAsync(new CompleteWeighmentCommand(opened.Id, opened.Revision, new CapturedWeight(20_500m, WeightCaptureMode.Manual, false)));

        Assert.Equal(20_500m, done.GrossKg);
        Assert.Equal(9_000m, done.TareKg);
        Assert.Equal(11_500m, done.NetKg);
    }

    [Fact]
    public async Task Slip_numbers_increase_per_weighment()
    {
        var service = CreateService();
        var a = await service.StartAsync(Start(10_000m, "AA11"));
        var b = await service.StartAsync(Start(10_000m, "BB22"));
        Assert.Equal("MRF/2026/A1/00001", a.SlipNumber);
        Assert.Equal("MRF/2026/A1/00002", b.SlipNumber);
    }

    [Fact]
    public async Task Vehicle_with_open_weighment_is_blocked_by_default()
    {
        var service = CreateService();
        await service.StartAsync(Start(10_000m, "MH12AB1234"));

        var ex = await Assert.ThrowsAsync<DomainException>(() => service.StartAsync(Start(10_000m, "mh 12 ab 1234")));
        Assert.Equal("weighment.vehicle_open", ex.Code);
        Assert.Single(_store.Transactions);
    }

    [Fact]
    public async Task Vehicle_duplicates_allowed_when_configured()
    {
        _rules.Rules = new WeighmentRules { DuplicateVehicleRule = DuplicateVehicleRule.Allow };
        var service = CreateService();
        await service.StartAsync(Start(10_000m, "MH12AB1234"));
        await service.StartAsync(Start(10_000m, "MH12AB1234"));
        Assert.Equal(2, _store.Transactions.Count);
    }

    [Fact]
    public async Task Operator_cannot_cancel()
    {
        var service = CreateService();
        var opened = await service.StartAsync(Start(10_000m));

        var ex = await Assert.ThrowsAsync<AccessDeniedException>(() => service.CancelAsync(new CancelWeighmentCommand(opened.Id, opened.Revision, "test")));
        Assert.Equal(Permission.CancelTransaction, ex.Permission);
        Assert.Equal(WeighmentStatus.Open, _store.Transactions.Single().Status);
    }

    [Fact]
    public async Task Supervisor_cancel_is_audited_with_reason()
    {
        _session = new FakeSession(UserRole.Supervisor);
        var service = CreateService();
        var opened = await service.StartAsync(Start(10_000m));

        var cancelled = await service.CancelAsync(new CancelWeighmentCommand(opened.Id, opened.Revision, "Wrong material"));

        Assert.Equal(WeighmentStatus.Cancelled, cancelled.Status);
        var audit = _store.Audit.Last();
        Assert.Equal(AuditAction.WeighmentCancelled, audit.Action);
        Assert.Equal("Wrong material", audit.Reason);
    }

    [Fact]
    public async Task Manual_entry_requires_permission()
    {
        _session.Permissions.Remove(Permission.EnterManualWeight);
        var service = CreateService();

        var ex = await Assert.ThrowsAsync<AccessDeniedException>(() => service.StartAsync(Start(10_000m)));
        Assert.Equal(Permission.EnterManualWeight, ex.Permission);
        Assert.Empty(_store.Transactions);
    }

    [Fact]
    public async Task Manual_reading_is_never_marked_stable()
    {
        var service = CreateService();
        await service.StartAsync(Start(10_000m, mode: WeightCaptureMode.Manual, stable: true));
        Assert.False(_store.Transactions.Single().FirstReading.WasStable);
    }

    [Fact]
    public async Task Unstable_automatic_reading_is_rejected()
    {
        var service = CreateService();
        var ex = await Assert.ThrowsAsync<DomainException>(() => service.StartAsync(Start(10_000m, mode: WeightCaptureMode.Automatic, stable: false)));
        Assert.Equal("rules.unstable_reading", ex.Code);
    }

    [Fact]
    public async Task Gross_below_tare_is_rejected_and_nothing_is_saved()
    {
        var service = CreateService();
        var opened = await service.StartAsync(Start(8_000m));
        var savesBefore = _store.SaveCount;

        await Assert.ThrowsAsync<DomainException>(() =>
            service.CompleteAsync(new CompleteWeighmentCommand(opened.Id, opened.Revision, new CapturedWeight(9_000m, WeightCaptureMode.Manual, false))));

        Assert.Equal(savesBefore, _store.SaveCount);
        Assert.Single(_store.Audit);
        Assert.Single(_store.Outbox);
    }

    [Fact]
    public async Task Stale_revision_is_rejected()
    {
        var service = CreateService();
        var opened = await service.StartAsync(Start(10_000m));

        await Assert.ThrowsAsync<ConcurrencyException>(() =>
            service.CompleteAsync(new CompleteWeighmentCommand(opened.Id, opened.Revision + 1, new CapturedWeight(5_000m, WeightCaptureMode.Manual, false))));
    }

    [Fact]
    public async Task Other_clients_transactions_are_invisible()
    {
        var service = CreateService();
        var opened = await service.StartAsync(Start(10_000m));

        // Same installation, different tenant: must look like the record does not exist.
        _session.ClientId = Guid.CreateVersion7();
        await Assert.ThrowsAsync<NotFoundException>(() =>
            service.CompleteAsync(new CompleteWeighmentCommand(opened.Id, opened.Revision, new CapturedWeight(5_000m, WeightCaptureMode.Manual, false))));
    }

    [Fact]
    public async Task Disabled_direction_is_rejected()
    {
        _rules.Rules = new WeighmentRules { OutwardEnabled = false };
        var service = CreateService();
        var command = Start(10_000m) with { Direction = WeighmentDirection.Outward };

        var ex = await Assert.ThrowsAsync<DomainException>(() => service.StartAsync(command));
        Assert.Equal("rules.direction_disabled", ex.Code);
    }

    [Fact]
    public async Task Outbox_items_carry_tenant_and_entity_type()
    {
        var service = CreateService();
        await service.StartAsync(Start(10_000m));

        var item = Assert.Single(_store.Outbox);
        Assert.Equal(_session.ClientId, item.ClientId);
        Assert.Equal(WeighmentService.EntityType, item.EntityType);
        Assert.Equal(SyncOperation.Upsert, item.Operation);
    }

    [Fact]
    public async Task Unknown_inactive_or_other_site_material_is_rejected()
    {
        _store.AnyMaterialExists = false;
        var service = CreateService();

        Assert.Equal("weighment.material_unavailable", (await Assert.ThrowsAsync<DomainException>(() => service.StartAsync(Start(10_000m)))).Code);

        var inactive = Material.Create(Guid.CreateVersion7(), _session.ClientId, "M1", "Paper", null, null, DateTimeOffset.UnixEpoch);
        inactive.SetActive(false, DateTimeOffset.UnixEpoch);
        var otherSite = Material.Create(Guid.CreateVersion7(), _session.ClientId, "M2", "Glass", null, [Guid.CreateVersion7()], DateTimeOffset.UnixEpoch);
        _store.Materials.AddRange([inactive, otherSite]);

        foreach (var material in new[] { inactive, otherSite })
        {
            var command = Start(10_000m) with { MaterialId = material.Id };
            Assert.Equal("weighment.material_unavailable", (await Assert.ThrowsAsync<DomainException>(() => service.StartAsync(command))).Code);
        }

        Assert.Empty(_store.Transactions);
    }

    [Theory]
    [InlineData(PartyRoles.Customer, WeighmentDirection.Inward, false)]
    [InlineData(PartyRoles.Supplier, WeighmentDirection.Inward, true)]
    [InlineData(PartyRoles.Supplier, WeighmentDirection.Outward, false)]
    [InlineData(PartyRoles.Both, WeighmentDirection.Outward, true)]
    public async Task Party_role_must_match_direction(PartyRoles roles, WeighmentDirection direction, bool allowed)
    {
        var party = Party.Create(Guid.CreateVersion7(), _session.ClientId, "P1", "Acme Recyclers", roles, null, null, null, null, DateTimeOffset.UnixEpoch);
        _store.Parties.Add(party);
        var command = Start(10_000m) with { Direction = direction, PartyId = party.Id };

        if (allowed)
        {
            await CreateService().StartAsync(command);
            Assert.Single(_store.Transactions);
        }
        else
        {
            var ex = await Assert.ThrowsAsync<DomainException>(() => CreateService().StartAsync(command));
            Assert.Equal("weighment.party_role", ex.Code);
        }
    }
}
