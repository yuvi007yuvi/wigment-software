using MRF.Weighment.Domain.Common;

namespace MRF.Weighment.Domain.Weighing;

/// <summary>
/// One vehicle weighment: a first reading, then a second reading that completes it.
/// Net = Gross - Tare, where gross/tare are determined by the configured sequence.
/// </summary>
public sealed class WeighmentTransaction : Entity, ISiteEntity
{
    // Required by ORM materialization.
    private WeighmentTransaction()
    {
        SlipNumber = string.Empty;
        VehicleNumber = null!;
        FirstReading = null!;
    }

    private WeighmentTransaction(Guid id, WeighmentStart start)
        : base(id)
    {
        ClientId = start.ClientId;
        SiteId = start.SiteId;
        InstallationId = start.InstallationId;
        SlipNumber = start.SlipNumber.Trim();
        Direction = start.Direction;
        Sequence = start.Sequence;
        VehicleNumber = start.VehicleNumber;
        MaterialId = start.MaterialId;
        PartyId = start.PartyId;
        DriverName = Normalize(start.DriverName);
        DriverMobile = Normalize(start.DriverMobile);
        Remarks = Normalize(start.Remarks);
        FirstReading = start.FirstReading;
        VehicleId = start.VehicleId;
        SourceId = start.SourceId;
        DestinationId = start.DestinationId;
        Method = start.Method;
        Status = WeighmentStatus.Open;
        CreatedAtUtc = start.FirstReading.CapturedAtUtc;
        CreatedByUserId = start.FirstReading.CapturedByUserId;
        UpdatedAtUtc = CreatedAtUtc;
        Revision = 1;
    }

    public Guid ClientId { get; private set; }

    public Guid SiteId { get; private set; }

    public Guid InstallationId { get; private set; }

    public string SlipNumber { get; private set; }

    public WeighmentDirection Direction { get; private set; }

    public WeighmentSequence Sequence { get; private set; }

    public VehicleNumber VehicleNumber { get; private set; }

    public Guid MaterialId { get; private set; }

    /// <summary>Supplier (inward) or customer (outward).</summary>
    public Guid? PartyId { get; private set; }

    public string? DriverName { get; private set; }

    public string? DriverMobile { get; private set; }

    public string? Remarks { get; private set; }

    /// <summary>The registered vehicle, when the vehicle master is used.</summary>
    public Guid? VehicleId { get; private set; }

    public Guid? SourceId { get; private set; }

    public Guid? DestinationId { get; private set; }

    public WeighmentMethod Method { get; private set; }

    public WeightReading FirstReading { get; private set; }

    public WeightReading? SecondReading { get; private set; }

    public WeighmentStatus Status { get; private set; }

    public DateTimeOffset CreatedAtUtc { get; private set; }

    public Guid CreatedByUserId { get; private set; }

    public DateTimeOffset UpdatedAtUtc { get; private set; }

    public DateTimeOffset? CancelledAtUtc { get; private set; }

    public Guid? CancelledByUserId { get; private set; }

    public string? CancellationReason { get; private set; }

    /// <summary>
    /// Incremented on every change. Used for optimistic concurrency locally and for
    /// conflict detection during cloud sync.
    /// </summary>
    public int Revision { get; private set; }

    public WeightReading? GrossReading => Sequence == WeighmentSequence.GrossFirst ? FirstReading : SecondReading;

    public WeightReading? TareReading => Sequence == WeighmentSequence.TareFirst ? FirstReading : SecondReading;

    public Weight? NetWeight =>
        GrossReading is { } gross && TareReading is { } tare ? gross.Weight - tare.Weight : null;

    public static WeighmentTransaction Start(Guid id, WeighmentStart start)
    {
        ArgumentNullException.ThrowIfNull(start);
        RequireId(start.ClientId, "client");
        RequireId(start.SiteId, "site");
        RequireId(start.InstallationId, "installation");
        RequireId(start.MaterialId, "material");
        ArgumentNullException.ThrowIfNull(start.VehicleNumber);
        ArgumentNullException.ThrowIfNull(start.FirstReading);
        RequireId(start.FirstReading.CapturedByUserId, "user");

        if (string.IsNullOrWhiteSpace(start.SlipNumber))
        {
            throw new DomainException("weighment.slip_required", "Slip number is required.");
        }

        return new WeighmentTransaction(id, start);
    }

    public void CaptureSecondReading(WeightReading reading)
    {
        ArgumentNullException.ThrowIfNull(reading);
        RequireId(reading.CapturedByUserId, "user");

        if (Status != WeighmentStatus.Open)
        {
            throw new DomainException("weighment.not_open", "Second weight can only be captured for an open weighment.");
        }

        if (reading.Mode == WeightCaptureMode.StoredTare)
        {
            // A stored tare was recorded on an earlier empty weighing, so it may predate the gross.
            if (Method != WeighmentMethod.SinglePassStoredTare || Sequence != WeighmentSequence.GrossFirst)
            {
                throw new DomainException("weighment.stored_tare_method", "A stored tare can only complete a single-pass weighment.");
            }
        }
        else if (reading.CapturedAtUtc < FirstReading.CapturedAtUtc)
        {
            throw new DomainException("weighment.reading_before_first", "Second reading cannot be earlier than the first reading.");
        }

        var (gross, tare) = Sequence == WeighmentSequence.GrossFirst
            ? (FirstReading.Weight, reading.Weight)
            : (reading.Weight, FirstReading.Weight);

        if (gross < tare)
        {
            throw new DomainException(
                "weighment.gross_less_than_tare",
                $"Gross weight ({gross}) cannot be less than tare weight ({tare}). Check the weighment sequence.");
        }

        SecondReading = reading;
        Status = WeighmentStatus.Completed;
        Touch(reading.CapturedAtUtc);
    }

    public void Cancel(Guid userId, string reason, DateTimeOffset atUtc)
    {
        RequireId(userId, "user");
        if (Status == WeighmentStatus.Cancelled)
        {
            throw new DomainException("weighment.already_cancelled", "Weighment is already cancelled.");
        }

        if (string.IsNullOrWhiteSpace(reason))
        {
            throw new DomainException("weighment.cancel_reason_required", "A cancellation reason is required.");
        }

        Status = WeighmentStatus.Cancelled;
        CancelledAtUtc = atUtc;
        CancelledByUserId = userId;
        CancellationReason = reason.Trim();
        Touch(atUtc);
    }

    private void Touch(DateTimeOffset atUtc)
    {
        UpdatedAtUtc = atUtc;
        Revision++;
    }

    private static void RequireId(Guid value, string name)
    {
        if (value == Guid.Empty)
        {
            throw new DomainException($"weighment.{name}_required", $"The {name} id is required.");
        }
    }

    private static string? Normalize(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

/// <summary>Everything needed to open a weighment with its first reading.</summary>
public sealed record WeighmentStart(
    Guid ClientId,
    Guid SiteId,
    Guid InstallationId,
    string SlipNumber,
    WeighmentDirection Direction,
    WeighmentSequence Sequence,
    VehicleNumber VehicleNumber,
    Guid MaterialId,
    Guid? PartyId,
    string? DriverName,
    string? DriverMobile,
    string? Remarks,
    WeightReading FirstReading)
{
    public Guid? VehicleId { get; init; }

    public Guid? SourceId { get; init; }

    public Guid? DestinationId { get; init; }

    public WeighmentMethod Method { get; init; } = WeighmentMethod.TwoPass;
}
