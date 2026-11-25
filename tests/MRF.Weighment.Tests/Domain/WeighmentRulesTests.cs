using MRF.Weighment.Domain.Common;
using MRF.Weighment.Domain.Configuration;
using MRF.Weighment.Domain.Security;
using MRF.Weighment.Domain.Weighing;

namespace MRF.Weighment.Tests.Domain;

public class WeighmentRulesTests
{
    private static WeightReading Reading(decimal kg, WeightCaptureMode mode = WeightCaptureMode.Manual, bool stable = false) =>
        new(Weight.FromKilograms(kg), DateTimeOffset.UnixEpoch, mode, Guid.CreateVersion7(), stable);

    [Fact]
    public void Rejects_weights_outside_configured_range()
    {
        var rules = new WeighmentRules { MinimumWeight = Weight.FromKilograms(500m), MaximumWeight = Weight.FromKilograms(60_000m) };

        Assert.Equal("rules.below_minimum", Assert.Throws<DomainException>(() => rules.EnsureReadingAcceptable(Reading(499m))).Code);
        Assert.Equal("rules.above_maximum", Assert.Throws<DomainException>(() => rules.EnsureReadingAcceptable(Reading(60_001m))).Code);
        rules.EnsureReadingAcceptable(Reading(500m));
        rules.EnsureReadingAcceptable(Reading(60_000m));
    }

    [Fact]
    public void Enforces_capture_modes_and_stability()
    {
        var manualOnly = new WeighmentRules { AutomaticCaptureAllowed = false };
        Assert.Equal("rules.automatic_disabled", Assert.Throws<DomainException>(() => manualOnly.EnsureReadingAcceptable(Reading(1000m, WeightCaptureMode.Automatic, true))).Code);

        var autoOnly = new WeighmentRules { ManualEntryAllowed = false };
        Assert.Equal("rules.manual_disabled", Assert.Throws<DomainException>(() => autoOnly.EnsureReadingAcceptable(Reading(1000m))).Code);
        Assert.Equal("rules.unstable_reading", Assert.Throws<DomainException>(() => autoOnly.EnsureReadingAcceptable(Reading(1000m, WeightCaptureMode.Automatic, false))).Code);
        autoOnly.EnsureReadingAcceptable(Reading(1000m, WeightCaptureMode.Automatic, true));
    }

    [Fact]
    public void Fixed_sequence_rejects_override()
    {
        var rules = new WeighmentRules { DefaultSequence = WeighmentSequence.TareFirst, AllowSequenceOverride = false };
        Assert.Equal(WeighmentSequence.TareFirst, rules.ResolveSequence(null));
        Assert.Equal(WeighmentSequence.TareFirst, rules.ResolveSequence(WeighmentSequence.TareFirst));
        Assert.Throws<DomainException>(() => rules.ResolveSequence(WeighmentSequence.GrossFirst));
    }

    [Fact]
    public void Reports_all_missing_required_fields()
    {
        var rules = new WeighmentRules { RequiredFields = WeighmentField.Party | WeighmentField.DriverName };
        var ex = Assert.Throws<DomainException>(() => rules.EnsureRequiredFields(null, " ", null, null));
        Assert.Contains("supplier/customer", ex.Message, StringComparison.Ordinal);
        Assert.Contains("driver name", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Invalid_configuration_is_detected()
    {
        Assert.Throws<DomainException>(() => new WeighmentRules { InwardEnabled = false, OutwardEnabled = false }.EnsureValid());
        Assert.Throws<DomainException>(() => new WeighmentRules { ManualEntryAllowed = false, AutomaticCaptureAllowed = false }.EnsureValid());
        Assert.Throws<DomainException>(() => new WeighmentRules { MinimumWeight = Weight.FromKilograms(10m), MaximumWeight = Weight.FromKilograms(10m) }.EnsureValid());
        new WeighmentRules().EnsureValid();
    }

    [Fact]
    public void Role_permissions_are_cumulative_and_operators_are_restricted()
    {
        var op = DefaultRolePermissions.For(UserRole.Operator);
        var sup = DefaultRolePermissions.For(UserRole.Supervisor);
        var admin = DefaultRolePermissions.For(UserRole.ClientAdmin);

        Assert.DoesNotContain(Permission.CancelTransaction, op);
        Assert.DoesNotContain(Permission.ReprintSlip, op);
        Assert.True(op.IsSubsetOf(sup));
        Assert.True(sup.IsSubsetOf(admin));
        Assert.DoesNotContain(Permission.ManageClients, admin);
        Assert.Equal(Enum.GetValues<Permission>().Length, DefaultRolePermissions.For(UserRole.SuperAdmin).Count);
    }
}
