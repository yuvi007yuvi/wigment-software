using MRF.Weighment.Domain.Common;
using MRF.Weighment.Domain.Weighing;

namespace MRF.Weighment.Tests.Domain;

public class WeighmentAmendTests
{
    private static readonly Guid Author = Guid.CreateVersion7();
    private static readonly Guid Web = Guid.CreateVersion7();
    private static readonly Guid Material = Guid.CreateVersion7();
    private static readonly DateTimeOffset T0 = new(2026, 3, 1, 8, 0, 0, TimeSpan.Zero);

    private static WeightReading Reading(decimal kg, DateTimeOffset at) =>
        new(Weight.FromKilograms(kg), at, WeightCaptureMode.Automatic, Author, WasStable: true);

    private static WeighmentTransaction Open(WeighmentSequence sequence, decimal firstKg) =>
        WeighmentTransaction.Start(
            Guid.CreateVersion7(),
            new WeighmentStart(
                Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7(), "S/0001", WeighmentDirection.Inward, sequence,
                VehicleNumber.Parse("AB12CD3456"), Material, PartyId: null, DriverName: "Ramesh", DriverMobile: null, Remarks: null,
                Reading(firstKg, T0)));

    private static WeighmentTransaction Completed(WeighmentSequence sequence = WeighmentSequence.GrossFirst)
    {
        var tx = Open(sequence, sequence == WeighmentSequence.GrossFirst ? 20_000m : 8_000m);
        tx.CaptureSecondReading(Reading(sequence == WeighmentSequence.GrossFirst ? 8_000m : 20_000m, T0.AddMinutes(20)));
        return tx;
    }

    private static WeighmentAmendment Same(WeighmentTransaction t, Weight? gross = null, Weight? tare = null) =>
        new(t.VehicleNumber, t.VehicleId, t.MaterialId, t.PartyId, t.SourceId, t.DestinationId, t.DriverName, t.DriverMobile, t.Remarks, gross, tare);

    [Fact]
    public void Amending_details_keeps_the_weights_and_bumps_the_revision()
    {
        var tx = Completed();
        var before = tx.Revision;

        tx.Amend(Same(tx) with { VehicleNumber = VehicleNumber.Parse("UP85XY0001"), DriverName = "  Suresh ", Remarks = "  " }, Web, T0.AddDays(1));

        Assert.Equal("UP85XY0001", tx.VehicleNumber.Value);
        Assert.Equal("Suresh", tx.DriverName);
        Assert.Null(tx.Remarks);
        Assert.Equal(20_000m, tx.GrossReading!.Weight.Kilograms);
        Assert.Equal(WeightCaptureMode.Automatic, tx.GrossReading.Mode);
        Assert.Equal(before + 1, tx.Revision);
        Assert.Equal(T0.AddDays(1), tx.UpdatedAtUtc);
        Assert.Equal(WeighmentStatus.Completed, tx.Status);
    }

    [Theory]
    [InlineData(WeighmentSequence.GrossFirst)]
    [InlineData(WeighmentSequence.TareFirst)]
    public void A_changed_weight_becomes_a_manual_entry_by_the_editor_and_net_follows(WeighmentSequence sequence)
    {
        var tx = Completed(sequence);

        tx.Amend(Same(tx, gross: Weight.FromKilograms(21_500m), tare: Weight.FromKilograms(8_000m)), Web, T0.AddDays(1));

        Assert.Equal(21_500m, tx.GrossReading!.Weight.Kilograms);
        Assert.Equal(WeightCaptureMode.Manual, tx.GrossReading.Mode);
        Assert.Equal(Web, tx.GrossReading.CapturedByUserId);
        Assert.False(tx.GrossReading.WasStable);
        Assert.Equal(T0 + (sequence == WeighmentSequence.GrossFirst ? TimeSpan.Zero : TimeSpan.FromMinutes(20)), tx.GrossReading.CapturedAtUtc); // when it was weighed never changes
        Assert.Equal(8_000m, tx.TareReading!.Weight.Kilograms);
        Assert.Equal(WeightCaptureMode.Automatic, tx.TareReading.Mode); // unchanged weight keeps its original reading
        Assert.Equal(13_500m, tx.NetWeight!.Value.Kilograms);
    }

    [Fact]
    public void Gross_cannot_be_less_than_tare_and_nothing_changes_when_refused()
    {
        var tx = Completed();

        var ex = Assert.Throws<DomainException>(() => tx.Amend(Same(tx, tare: Weight.FromKilograms(25_000m)) with { DriverName = "Changed" }, Web, T0.AddDays(1)));

        Assert.Equal("weighment.gross_less_than_tare", ex.Code);
        Assert.Equal("Ramesh", tx.DriverName);
        Assert.Equal(8_000m, tx.TareReading!.Weight.Kilograms);
        Assert.Equal(2, tx.Revision);
    }

    [Fact]
    public void Only_a_reading_that_exists_can_be_edited()
    {
        var tx = Open(WeighmentSequence.GrossFirst, 20_000m);

        Assert.Equal("weighment.reading_missing", Assert.Throws<DomainException>(() => tx.Amend(Same(tx, tare: Weight.FromKilograms(1m)), Web, T0)).Code);

        tx.Amend(Same(tx, gross: Weight.FromKilograms(20_500m)), Web, T0.AddMinutes(5));
        Assert.Equal(20_500m, tx.GrossReading!.Weight.Kilograms);
        Assert.Equal(WeighmentStatus.Open, tx.Status);
    }

    [Fact]
    public void A_cancelled_weighment_cannot_be_amended()
    {
        var tx = Completed();
        tx.Cancel(Author, "wrong vehicle", T0.AddHours(1));

        Assert.Equal("weighment.amend_cancelled", Assert.Throws<DomainException>(() => tx.Amend(Same(tx), Web, T0.AddHours(2))).Code);
    }

    [Fact]
    public void An_amendment_needs_a_user_and_a_material()
    {
        var tx = Completed();

        Assert.Equal("weighment.user_required", Assert.Throws<DomainException>(() => tx.Amend(Same(tx), Guid.Empty, T0)).Code);
        Assert.Equal("weighment.material_required", Assert.Throws<DomainException>(() => tx.Amend(Same(tx) with { MaterialId = Guid.Empty }, Web, T0)).Code);
    }
}
