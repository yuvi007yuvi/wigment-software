using MRF.Weighment.Domain.Common;
using MRF.Weighment.Domain.Weighing;

namespace MRF.Weighment.Tests.Domain;

public class WeighmentTransactionTests
{
    private static readonly Guid UserId = Guid.CreateVersion7();
    private static readonly DateTimeOffset T0 = new(2026, 3, 1, 8, 0, 0, TimeSpan.Zero);

    private static WeightReading Reading(decimal kg, DateTimeOffset at) =>
        new(Weight.FromKilograms(kg), at, WeightCaptureMode.Manual, UserId, WasStable: false);

    private static WeighmentTransaction Open(WeighmentSequence sequence, decimal firstKg) =>
        WeighmentTransaction.Start(
            Guid.CreateVersion7(),
            new WeighmentStart(
                Guid.CreateVersion7(),
                Guid.CreateVersion7(),
                Guid.CreateVersion7(),
                "S/0001",
                WeighmentDirection.Inward,
                sequence,
                VehicleNumber.Parse("AB12CD3456"),
                Guid.CreateVersion7(),
                PartyId: null,
                DriverName: "  ",
                DriverMobile: null,
                Remarks: " note ",
                Reading(firstKg, T0)));

    [Fact]
    public void Gross_first_sequence_computes_net()
    {
        var tx = Open(WeighmentSequence.GrossFirst, 25_000m);
        tx.CaptureSecondReading(Reading(10_000m, T0.AddMinutes(30)));

        Assert.Equal(WeighmentStatus.Completed, tx.Status);
        Assert.Equal(25_000m, tx.GrossReading!.Weight.Kilograms);
        Assert.Equal(10_000m, tx.TareReading!.Weight.Kilograms);
        Assert.Equal(15_000m, tx.NetWeight!.Value.Kilograms);
        Assert.Equal(2, tx.Revision);
    }

    [Fact]
    public void Tare_first_sequence_computes_net()
    {
        var tx = Open(WeighmentSequence.TareFirst, 9_500m);
        tx.CaptureSecondReading(Reading(21_250m, T0.AddMinutes(45)));

        Assert.Equal(21_250m, tx.GrossReading!.Weight.Kilograms);
        Assert.Equal(9_500m, tx.TareReading!.Weight.Kilograms);
        Assert.Equal(11_750m, tx.NetWeight!.Value.Kilograms);
    }

    [Theory]
    [InlineData(WeighmentSequence.GrossFirst, 10_000, 12_000)]
    [InlineData(WeighmentSequence.TareFirst, 12_000, 10_000)]
    public void Gross_less_than_tare_is_rejected(WeighmentSequence sequence, int firstKg, int secondKg)
    {
        var tx = Open(sequence, firstKg);
        var ex = Assert.Throws<DomainException>(() => tx.CaptureSecondReading(Reading(secondKg, T0.AddMinutes(10))));

        Assert.Equal("weighment.gross_less_than_tare", ex.Code);
        Assert.Equal(WeighmentStatus.Open, tx.Status);
        Assert.Null(tx.SecondReading);
    }

    [Fact]
    public void Equal_gross_and_tare_gives_zero_net()
    {
        var tx = Open(WeighmentSequence.GrossFirst, 10_000m);
        tx.CaptureSecondReading(Reading(10_000m, T0.AddMinutes(1)));
        Assert.Equal(Weight.Zero, tx.NetWeight);
    }

    [Fact]
    public void Open_weighment_has_no_net_weight()
    {
        var tx = Open(WeighmentSequence.GrossFirst, 10_000m);
        Assert.Null(tx.NetWeight);
        Assert.Null(tx.TareReading);
    }

    [Fact]
    public void Second_reading_cannot_precede_first()
    {
        var tx = Open(WeighmentSequence.GrossFirst, 10_000m);
        var ex = Assert.Throws<DomainException>(() => tx.CaptureSecondReading(Reading(5_000m, T0.AddSeconds(-1))));
        Assert.Equal("weighment.reading_before_first", ex.Code);
    }

    [Fact]
    public void Completed_weighment_cannot_take_another_reading()
    {
        var tx = Open(WeighmentSequence.GrossFirst, 10_000m);
        tx.CaptureSecondReading(Reading(5_000m, T0.AddMinutes(1)));

        var ex = Assert.Throws<DomainException>(() => tx.CaptureSecondReading(Reading(4_000m, T0.AddMinutes(2))));
        Assert.Equal("weighment.not_open", ex.Code);
    }

    [Fact]
    public void Cancel_requires_reason_and_records_who_and_when()
    {
        var tx = Open(WeighmentSequence.GrossFirst, 10_000m);

        Assert.Throws<DomainException>(() => tx.Cancel(UserId, " ", T0.AddMinutes(1)));

        tx.Cancel(UserId, " wrong vehicle ", T0.AddMinutes(1));
        Assert.Equal(WeighmentStatus.Cancelled, tx.Status);
        Assert.Equal("wrong vehicle", tx.CancellationReason);
        Assert.Equal(UserId, tx.CancelledByUserId);

        var ex = Assert.Throws<DomainException>(() => tx.Cancel(UserId, "again", T0.AddMinutes(2)));
        Assert.Equal("weighment.already_cancelled", ex.Code);
    }

    [Fact]
    public void Optional_text_is_trimmed_and_blank_becomes_null()
    {
        var tx = Open(WeighmentSequence.GrossFirst, 10_000m);
        Assert.Null(tx.DriverName);
        Assert.Equal("note", tx.Remarks);
    }

    [Fact]
    public void Ids_are_version_7_uuids()
    {
        Assert.Equal(7, Entity.NewId().Version);
    }
}
