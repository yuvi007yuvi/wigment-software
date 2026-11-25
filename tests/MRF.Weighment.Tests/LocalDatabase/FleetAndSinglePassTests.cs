using Microsoft.EntityFrameworkCore;
using MRF.Weighment.Application.Configuration;
using MRF.Weighment.Application.Errors;
using MRF.Weighment.Application.Masters;
using MRF.Weighment.Application.Printing;
using MRF.Weighment.Application.Security;
using MRF.Weighment.Application.Weighing;
using MRF.Weighment.ClientConfiguration;
using MRF.Weighment.Domain.Common;
using MRF.Weighment.Domain.Configuration;
using MRF.Weighment.Domain.Security;
using MRF.Weighment.Domain.Weighing;
using MRF.Weighment.LocalDatabase;

namespace MRF.Weighment.Tests.LocalDatabase;

/// <summary>WSMS-style masters (vehicle types, vehicles with stored tare, sources, destinations) and the single-pass method.</summary>
public class FleetAndSinglePassTests
{
    private const string OperatorPassword = "operator-pass-1";

    private static async Task UseMethodAsync(LocalDbHarness h, WeighmentMethod method, bool allowTareOverride = true)
    {
        var profile = await h.RunAsync<ConfigurationService, ClientConfigurationProfile>(c => c.GetProfileAsync());
        await h.RunAsync<ConfigurationService, ClientConfigurationProfile>(c => c.UpdateDefaultsAsync(
            profile.Defaults with { Weighment = profile.Defaults.Weighment with { Method = method, AllowTareOverride = allowTareOverride } },
            profile.Revision,
            null));
    }

    private static Task<VehicleTypeSummary> TypeAsync(LocalDbHarness h, string code, decimal? defaultTare) =>
        h.RunAsync<FleetService, VehicleTypeSummary>(f => f.SaveVehicleTypeAsync(null, 0, code, code + " type", defaultTare));

    private static Task<VehicleSummary> VehicleAsync(LocalDbHarness h, string number, Guid typeId, decimal? tare) =>
        h.RunAsync<FleetService, VehicleSummary>(f => f.SaveVehicleAsync(null, 0, new VehicleInput(number, typeId, "Ramesh", "+91 90000 11111", "Owner Co", tare)));

    private static SinglePassCommand Single(LocalDbHarness h, Guid vehicleId, decimal grossKg, decimal? tareOverride = null) =>
        new(WeighmentDirection.Inward, vehicleId, h.MaterialId, null, null, null, null, new CapturedWeight(grossKg, WeightCaptureMode.Automatic, WasStable: true), tareOverride);

    [Fact]
    public async Task Vehicle_master_holds_stored_tare_and_falls_back_to_type_default()
    {
        await using var h = await LocalDbHarness.CreateAsync();
        await h.ProvisionAndSignInAsync();
        var tipper = await TypeAsync(h, "TIPPER", 6_500m);

        var own = await VehicleAsync(h, "mh 12 ab 1234", tipper.Id, 7_120m);
        var noOwnTare = await VehicleAsync(h, "MH12CD5678", tipper.Id, null);

        Assert.Equal("MH12AB1234", own.Number);
        Assert.Equal(7_120m, own.EffectiveTareKg);
        Assert.NotNull(own.TareRecordedAtUtc);
        Assert.Null(noOwnTare.StoredTareKg);
        Assert.Equal(6_500m, noOwnTare.EffectiveTareKg);
        Assert.Equal("Ramesh", own.DriverName);

        var ex = await Assert.ThrowsAsync<DomainException>(() => VehicleAsync(h, "MH-12-AB-1234", tipper.Id, null));
        Assert.Equal("vehicle.number_taken", ex.Code);
    }

    [Fact]
    public async Task Single_pass_uses_stored_tare_and_completes_in_one_step()
    {
        await using var h = await LocalDbHarness.CreateAsync();
        await h.ProvisionAndSignInAsync();
        await UseMethodAsync(h, WeighmentMethod.SinglePassStoredTare);
        var type = await TypeAsync(h, "TIPPER", null);
        var truck = await VehicleAsync(h, "MH12AB1234", type.Id, 9_870m);
        var source = await h.RunAsync<FleetService, SourceSummary>(f => f.SaveSourceAsync(null, 0, "W12", "Ward 12", "North zone"));
        var destination = await h.RunAsync<FleetService, DestinationSummary>(f => f.SaveDestinationAsync(null, 0, "MRF", "MRF line 1", null, isDefault: true));

        var result = await h.RunAsync<WeighmentService, WeighmentSummary>(s => s.RecordSinglePassAsync(
            Single(h, truck.Id, 24_560m) with { SourceId = source.Id, DestinationId = destination.Id }));

        Assert.Equal(WeighmentStatus.Completed, result.Status);
        Assert.Equal(24_560m, result.GrossKg);
        Assert.Equal(9_870m, result.TareKg);
        Assert.Equal(14_690m, result.NetKg);

        await h.RunAsync<WeighmentDbContext>(async db =>
        {
            var tx = await db.WeighmentTransactions.SingleAsync();
            Assert.Equal(WeighmentMethod.SinglePassStoredTare, tx.Method);
            Assert.Equal(truck.Id, tx.VehicleId);
            Assert.Equal(source.Id, tx.SourceId);
            Assert.Equal(destination.Id, tx.DestinationId);
            Assert.Equal(WeightCaptureMode.StoredTare, tx.SecondReading!.Mode);
            Assert.Equal("Ramesh", tx.DriverName); // defaulted from the vehicle master
        });

        // And the slip says where the tare came from.
        var slip = await h.RunAsync<SlipService, SlipData>(s => s.PrepareAsync(result.Id));
        Assert.Equal("Stored tare", slip.Tare.CaptureMode);
        Assert.Equal("TIPPER type", slip.VehicleType);
        Assert.Equal("Ward 12", slip.Source);
        Assert.Equal("MRF line 1", slip.Destination);
    }

    [Fact]
    public async Task Single_pass_falls_back_to_vehicle_type_default_tare()
    {
        await using var h = await LocalDbHarness.CreateAsync();
        await h.ProvisionAndSignInAsync();
        await UseMethodAsync(h, WeighmentMethod.SinglePassStoredTare);
        var type = await TypeAsync(h, "AUTO", 1_200m);
        var auto = await VehicleAsync(h, "UP80XY0001", type.Id, null);

        var result = await h.RunAsync<WeighmentService, WeighmentSummary>(s => s.RecordSinglePassAsync(Single(h, auto.Id, 1_850m)));
        Assert.Equal(650m, result.NetKg);
    }

    [Fact]
    public async Task Single_pass_without_any_tare_is_refused_and_uses_no_slip_number()
    {
        await using var h = await LocalDbHarness.CreateAsync();
        await h.ProvisionAndSignInAsync();
        await UseMethodAsync(h, WeighmentMethod.SinglePassStoredTare);
        var type = await TypeAsync(h, "TRUCK", null);
        var truck = await VehicleAsync(h, "MH12ZZ0001", type.Id, null);

        var ex = await Assert.ThrowsAsync<DomainException>(() => h.RunAsync<WeighmentService, WeighmentSummary>(s => s.RecordSinglePassAsync(Single(h, truck.Id, 10_000m))));
        Assert.Equal("weighment.no_stored_tare", ex.Code);

        await h.RunAsync<FleetService, VehicleSummary>(f => f.SaveVehicleAsync(truck.Id, truck.Revision, new VehicleInput("MH12ZZ0001", type.Id, null, null, null, 4_000m)));
        var ok = await h.RunAsync<WeighmentService, WeighmentSummary>(s => s.RecordSinglePassAsync(Single(h, truck.Id, 10_000m)));
        Assert.EndsWith("/00001", ok.SlipNumber, StringComparison.Ordinal);
        Assert.Equal(6_000m, ok.NetKg);
    }

    [Fact]
    public async Task Tare_override_needs_permission_and_site_allowance()
    {
        await using var h = await LocalDbHarness.CreateAsync();
        await h.ProvisionAndSignInAsync();
        await UseMethodAsync(h, WeighmentMethod.SinglePassStoredTare);
        var type = await TypeAsync(h, "TRUCK", null);
        var truck = await VehicleAsync(h, "MH12AB1234", type.Id, 9_000m);

        var overridden = await h.RunAsync<WeighmentService, WeighmentSummary>(s => s.RecordSinglePassAsync(Single(h, truck.Id, 20_000m, tareOverride: 9_250m)));
        Assert.Equal(10_750m, overridden.NetKg);

        await UseMethodAsync(h, WeighmentMethod.SinglePassStoredTare, allowTareOverride: false);
        var ex = await Assert.ThrowsAsync<DomainException>(() => h.RunAsync<WeighmentService, WeighmentSummary>(s => s.RecordSinglePassAsync(Single(h, truck.Id, 20_000m, tareOverride: 9_250m))));
        Assert.Equal("rules.tare_override", ex.Code);
    }

    [Fact]
    public async Task Gross_below_stored_tare_is_refused()
    {
        await using var h = await LocalDbHarness.CreateAsync();
        await h.ProvisionAndSignInAsync();
        await UseMethodAsync(h, WeighmentMethod.SinglePassStoredTare);
        var type = await TypeAsync(h, "TRUCK", null);
        var truck = await VehicleAsync(h, "MH12AB1234", type.Id, 9_000m);

        var ex = await Assert.ThrowsAsync<DomainException>(() => h.RunAsync<WeighmentService, WeighmentSummary>(s => s.RecordSinglePassAsync(Single(h, truck.Id, 8_000m))));
        Assert.Equal("weighment.gross_less_than_tare", ex.Code);
    }

    [Fact]
    public async Task Each_site_uses_only_its_configured_method()
    {
        await using var h = await LocalDbHarness.CreateAsync();
        await h.ProvisionAndSignInAsync();
        var type = await TypeAsync(h, "TRUCK", null);
        var truck = await VehicleAsync(h, "MH12AB1234", type.Id, 9_000m);

        // Default site method is two-pass: single pass is refused.
        Assert.Equal("rules.method", (await Assert.ThrowsAsync<DomainException>(() =>
            h.RunAsync<WeighmentService, WeighmentSummary>(s => s.RecordSinglePassAsync(Single(h, truck.Id, 20_000m))))).Code);

        await UseMethodAsync(h, WeighmentMethod.SinglePassStoredTare);
        var twoPass = new StartWeighmentCommand(WeighmentDirection.Inward, null, "MH12AB1234", h.MaterialId, null, null, null, null, new CapturedWeight(20_000m, WeightCaptureMode.Manual, false));
        Assert.Equal("rules.method", (await Assert.ThrowsAsync<DomainException>(() =>
            h.RunAsync<WeighmentService, WeighmentSummary>(s => s.StartAsync(twoPass)))).Code);
    }

    [Fact]
    public async Task Two_pass_with_registered_vehicle_takes_number_from_master()
    {
        await using var h = await LocalDbHarness.CreateAsync();
        await h.ProvisionAndSignInAsync();
        var type = await TypeAsync(h, "TRUCK", null);
        var truck = await VehicleAsync(h, "MH12AB1234", type.Id, null);

        var cmd = new StartWeighmentCommand(WeighmentDirection.Inward, null, "typed-differently", h.MaterialId, null, null, null, null, new CapturedWeight(20_000m, WeightCaptureMode.Manual, false))
        {
            VehicleId = truck.Id,
        };
        var started = await h.RunAsync<WeighmentService, WeighmentSummary>(s => s.StartAsync(cmd));
        Assert.Equal("MH12AB1234", started.VehicleNumber);
    }

    [Fact]
    public async Task Only_one_default_destination_and_inactive_vehicles_cannot_weigh()
    {
        await using var h = await LocalDbHarness.CreateAsync();
        await h.ProvisionAndSignInAsync();
        await h.RunAsync<FleetService, DestinationSummary>(f => f.SaveDestinationAsync(null, 0, "D1", "Line 1", null, isDefault: true));
        await h.RunAsync<FleetService, DestinationSummary>(f => f.SaveDestinationAsync(null, 0, "D2", "Landfill", null, isDefault: true));

        var destinations = await h.RunAsync<FleetService, IReadOnlyList<DestinationSummary>>(f => f.ListDestinationsAsync(availableHereOnly: true));
        Assert.Equal(["D2"], destinations.Where(d => d.IsDefault).Select(d => d.Code));
        Assert.Equal("D2", destinations[0].Code); // default listed first

        await UseMethodAsync(h, WeighmentMethod.SinglePassStoredTare);
        var type = await TypeAsync(h, "TRUCK", null);
        var truck = await VehicleAsync(h, "MH12AB1234", type.Id, 9_000m);
        await h.RunAsync<FleetService, VehicleSummary>(f => f.SetVehicleActiveAsync(truck.Id, truck.Revision, false));
        Assert.Equal("weighment.vehicle_unavailable", (await Assert.ThrowsAsync<DomainException>(() =>
            h.RunAsync<WeighmentService, WeighmentSummary>(s => s.RecordSinglePassAsync(Single(h, truck.Id, 20_000m))))).Code);
    }

    [Fact]
    public async Task Operators_cannot_change_fleet_masters()
    {
        await using var h = await LocalDbHarness.CreateAsync();
        await h.ProvisionAndSignInAsync();
        await h.RunAsync<UserManagementService, UserSummary>(u => u.CreateAsync(new CreateUserCommand("op1", "Op", UserRole.Operator, [], OperatorPassword)));
        await h.SignInAsync("op1", OperatorPassword);

        await Assert.ThrowsAsync<AccessDeniedException>(() => TypeAsync(h, "X", null));
        Assert.Empty(await h.RunAsync<FleetService, IReadOnlyList<VehicleSummary>>(f => f.ListVehiclesAsync(availableHereOnly: true)));
    }
}
