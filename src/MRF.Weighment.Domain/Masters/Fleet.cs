using MRF.Weighment.Domain.Common;
using MRF.Weighment.Domain.Weighing;

namespace MRF.Weighment.Domain.Masters;

/// <summary>A category of vehicle (e.g. tipper, compactor) with an optional default tare weight.</summary>
public sealed class VehicleType : MasterRecord
{
    private VehicleType()
    {
    }

    private VehicleType(Guid id, Guid clientId, string code, string name, DateTimeOffset atUtc)
        : base(id, clientId, code, name, null, atUtc)
    {
    }

    /// <summary>Used when a vehicle of this type has no stored tare of its own.</summary>
    public Weight? DefaultTare { get; private set; }

    public static VehicleType Create(Guid id, Guid clientId, string code, string name, Weight? defaultTare, DateTimeOffset atUtc) =>
        new(id, clientId, code, name, atUtc) { DefaultTare = PositiveOrNull(defaultTare) };

    public void Update(string name, Weight? defaultTare, DateTimeOffset atUtc)
    {
        DefaultTare = PositiveOrNull(defaultTare);
        UpdateCommon(name, null, atUtc);
    }

    internal static Weight? PositiveOrNull(Weight? weight) => weight is { } w && w > Weight.Zero ? w : null;
}

/// <summary>Where a load comes from (ward, collection point, customer site).</summary>
public sealed class Source : MasterRecord
{
    private Source()
    {
    }

    private Source(Guid id, Guid clientId, string code, string name, IEnumerable<Guid>? siteIds, DateTimeOffset atUtc)
        : base(id, clientId, code, name, siteIds, atUtc)
    {
    }

    public string? Location { get; private set; }

    public static Source Create(Guid id, Guid clientId, string code, string name, string? location, IEnumerable<Guid>? siteIds, DateTimeOffset atUtc) =>
        new(id, clientId, code, name, siteIds, atUtc) { Location = Clean(location) };

    public void Update(string name, string? location, IEnumerable<Guid>? siteIds, DateTimeOffset atUtc)
    {
        Location = Clean(location);
        UpdateCommon(name, siteIds, atUtc);
    }

    internal static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

/// <summary>Where a load goes (processing line, landfill, buyer). One may be the default.</summary>
public sealed class Destination : MasterRecord
{
    private Destination()
    {
    }

    private Destination(Guid id, Guid clientId, string code, string name, IEnumerable<Guid>? siteIds, DateTimeOffset atUtc)
        : base(id, clientId, code, name, siteIds, atUtc)
    {
    }

    public string? Location { get; private set; }

    /// <summary>Pre-selected on the weighment screen.</summary>
    public bool IsDefault { get; private set; }

    public static Destination Create(Guid id, Guid clientId, string code, string name, string? location, bool isDefault, IEnumerable<Guid>? siteIds, DateTimeOffset atUtc) =>
        new(id, clientId, code, name, siteIds, atUtc) { Location = Source.Clean(location), IsDefault = isDefault };

    public void Update(string name, string? location, bool isDefault, IEnumerable<Guid>? siteIds, DateTimeOffset atUtc)
    {
        Location = Source.Clean(location);
        IsDefault = isDefault;
        UpdateCommon(name, siteIds, atUtc);
    }

    /// <summary>Clears the default flag when another destination becomes the default.</summary>
    public void ClearDefault(DateTimeOffset atUtc)
    {
        if (IsDefault)
        {
            IsDefault = false;
            Touch(atUtc);
        }
    }
}

/// <summary>
/// A registered vehicle. Its stored tare (empty weight) lets a loaded vehicle be weighed in a
/// single pass. The tare's recording time and source are kept so stale tares can be spotted.
/// </summary>
public sealed class Vehicle : Entity, Common.ITenantEntity
{
    private Vehicle()
    {
        Number = null!;
        SiteIds = [];
    }

    private Vehicle(Guid id, Guid clientId, VehicleNumber number, Guid vehicleTypeId, DateTimeOffset atUtc)
        : base(id)
    {
        ClientId = clientId;
        Number = number;
        VehicleTypeId = vehicleTypeId;
        SiteIds = [];
        IsActive = true;
        CreatedAtUtc = atUtc;
        UpdatedAtUtc = atUtc;
        Revision = 1;
    }

    public Guid ClientId { get; private set; }

    public VehicleNumber Number { get; private set; }

    public Guid VehicleTypeId { get; private set; }

    public Guid? DefaultMaterialId { get; private set; }

    public string? DriverName { get; private set; }

    public string? DriverMobile { get; private set; }

    public string? Owner { get; private set; }

    public Weight? StoredTare { get; private set; }

    public DateTimeOffset? TareRecordedAtUtc { get; private set; }

    /// <summary>Sites where the vehicle may be weighed. Empty means all sites.</summary>
    public IReadOnlyList<Guid> SiteIds { get; private set; }

    public bool IsActive { get; private set; }

    public DateTimeOffset CreatedAtUtc { get; private set; }

    public DateTimeOffset UpdatedAtUtc { get; private set; }

    public int Revision { get; private set; }

    public static Vehicle Create(
        Guid id,
        Guid clientId,
        VehicleNumber number,
        Guid vehicleTypeId,
        string? driverName,
        string? driverMobile,
        string? owner,
        Weight? storedTare,
        DateTimeOffset atUtc)
    {
        if (clientId == Guid.Empty || vehicleTypeId == Guid.Empty)
        {
            throw new DomainException("vehicle.type_required", "A vehicle needs a client and a vehicle type.");
        }

        ArgumentNullException.ThrowIfNull(number);
        var vehicle = new Vehicle(id, clientId, number, vehicleTypeId, atUtc)
        {
            DriverName = Source.Clean(driverName),
            DriverMobile = Source.Clean(driverMobile),
            Owner = Source.Clean(owner),
        };
        vehicle.ApplyTare(storedTare, atUtc);
        return vehicle;
    }

    public void Update(Guid vehicleTypeId, string? driverName, string? driverMobile, string? owner, DateTimeOffset atUtc)
    {
        if (vehicleTypeId == Guid.Empty)
        {
            throw new DomainException("vehicle.type_required", "A vehicle type is required.");
        }

        VehicleTypeId = vehicleTypeId;
        DriverName = Source.Clean(driverName);
        DriverMobile = Source.Clean(driverMobile);
        Owner = Source.Clean(owner);
        Touch(atUtc);
    }

    /// <summary>Records a new tare (e.g. from an empty weighing or a re-tare).</summary>
    public void SetStoredTare(Weight? tare, DateTimeOffset atUtc)
    {
        ApplyTare(tare, atUtc);
        Touch(atUtc);
    }

    public void SetDefaultMaterial(Guid? materialId, DateTimeOffset atUtc)
    {
        DefaultMaterialId = materialId is { } id && id != Guid.Empty ? id : null;
        Touch(atUtc);
    }

    public void SetActive(bool active, DateTimeOffset atUtc)
    {
        if (IsActive != active)
        {
            IsActive = active;
            Touch(atUtc);
        }
    }

    public bool IsAvailableAt(Guid siteId) => IsActive && (SiteIds.Count == 0 || SiteIds.Contains(siteId));

    /// <summary>The tare to use for a single-pass weighing: the vehicle's own, else its type's default.</summary>
    public Weight? EffectiveTare(VehicleType? type) => StoredTare ?? type?.DefaultTare;

    private void ApplyTare(Weight? tare, DateTimeOffset atUtc)
    {
        StoredTare = VehicleType.PositiveOrNull(tare);
        TareRecordedAtUtc = StoredTare is null ? null : atUtc;
    }

    private void Touch(DateTimeOffset atUtc)
    {
        UpdatedAtUtc = atUtc;
        Revision++;
    }
}
