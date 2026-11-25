using MRF.Weighment.Domain.Weighing;

namespace MRF.Weighment.Application.Weighing;

/// <summary>A weight as captured from the indicator or typed by the operator.</summary>
public sealed record CapturedWeight(decimal Kilograms, WeightCaptureMode Mode, bool WasStable);

public sealed record StartWeighmentCommand(
    WeighmentDirection Direction,
    WeighmentSequence? Sequence,
    string VehicleNumber,
    Guid MaterialId,
    Guid? PartyId,
    string? DriverName,
    string? DriverMobile,
    string? Remarks,
    CapturedWeight FirstWeight)
{
    public Guid? VehicleId { get; init; }

    public Guid? SourceId { get; init; }

    public Guid? DestinationId { get; init; }
}

/// <summary>
/// Single-pass weighing (site method <see cref="WeighmentMethod.SinglePassStoredTare"/>): the
/// loaded vehicle is weighed once and the tare comes from the vehicle/vehicle-type master, unless
/// an authorised operator enters an override.
/// </summary>
public sealed record SinglePassCommand(
    WeighmentDirection Direction,
    Guid VehicleId,
    Guid MaterialId,
    Guid? PartyId,
    string? DriverName,
    string? DriverMobile,
    string? Remarks,
    CapturedWeight Gross,
    decimal? TareOverrideKg)
{
    public Guid? SourceId { get; init; }

    public Guid? DestinationId { get; init; }
}

public sealed record CompleteWeighmentCommand(Guid TransactionId, int ExpectedRevision, CapturedWeight SecondWeight);

public sealed record CancelWeighmentCommand(Guid TransactionId, int ExpectedRevision, string Reason);

/// <summary>Read model returned to the UI after each operation.</summary>
public sealed record WeighmentSummary(
    Guid Id,
    string SlipNumber,
    WeighmentStatus Status,
    WeighmentDirection Direction,
    WeighmentSequence Sequence,
    string VehicleNumber,
    decimal? GrossKg,
    decimal? TareKg,
    decimal? NetKg,
    int Revision)
{
    public static WeighmentSummary From(WeighmentTransaction t)
    {
        ArgumentNullException.ThrowIfNull(t);
        return new WeighmentSummary(
            t.Id,
            t.SlipNumber,
            t.Status,
            t.Direction,
            t.Sequence,
            t.VehicleNumber.Value,
            t.GrossReading?.Weight.Kilograms,
            t.TareReading?.Weight.Kilograms,
            t.NetWeight?.Kilograms,
            t.Revision);
    }
}
