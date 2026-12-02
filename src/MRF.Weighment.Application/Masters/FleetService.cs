using MRF.Weighment.Application.Abstractions;
using MRF.Weighment.Application.Common;
using MRF.Weighment.Application.Errors;
using MRF.Weighment.Domain.Auditing;
using MRF.Weighment.Domain.Common;
using MRF.Weighment.Domain.Masters;
using MRF.Weighment.Domain.Security;
using MRF.Weighment.Domain.Weighing;

namespace MRF.Weighment.Application.Masters;

public sealed record VehicleTypeSummary(Guid Id, string Code, string Name, decimal? DefaultTareKg, bool IsActive, int Revision)
{
    public static VehicleTypeSummary From(VehicleType t) => new(t.Id, t.Code, t.Name, t.DefaultTare?.Kilograms, t.IsActive, t.Revision);

    public override string ToString() => Name;
}

public sealed record VehicleSummary(
    Guid Id,
    string Number,
    Guid VehicleTypeId,
    string VehicleTypeName,
    string? DriverName,
    string? DriverMobile,
    string? Owner,
    decimal? StoredTareKg,
    decimal? EffectiveTareKg,
    DateTimeOffset? TareRecordedAtUtc,
    bool IsActive,
    int Revision,
    Guid? DefaultMaterialId = null)
{
    public override string ToString() => $"{Number} ({VehicleTypeName})";
}

public sealed record SourceSummary(Guid Id, string Code, string Name, string? Location, bool IsActive, int Revision)
{
    public override string ToString() => Name;
}

public sealed record DestinationSummary(Guid Id, string Code, string Name, string? Location, bool IsDefault, bool IsActive, int Revision)
{
    public override string ToString() => Name;
}

public sealed record VehicleInput(string Number, Guid VehicleTypeId, string? DriverName, string? DriverMobile, string? Owner, decimal? StoredTareKg, Guid? DefaultMaterialId = null);

/// <summary>
/// Vehicle types, vehicles (with stored tare), sources and destinations - the WSMS-style
/// masters. Changes need <see cref="Permission.ManageMasters"/>; lists of active records are
/// open to any signed-in user for weighment entry.
/// </summary>
public sealed class FleetService
{
    public const string VehicleEntityType = "vehicle";
    public const string VehicleTypeEntityType = "vehicle_type";
    public const string SourceEntityType = "source";
    public const string DestinationEntityType = "destination";

    private readonly ISessionContext _session;
    private readonly IMasterRepository _masters;
    private readonly IUnitOfWork _unitOfWork;
    private readonly ChangeRecorder _recorder;

    public FleetService(ISessionContext session, IMasterRepository masters, IUnitOfWork unitOfWork, ChangeRecorder recorder)
    {
        _session = session;
        _masters = masters;
        _unitOfWork = unitOfWork;
        _recorder = recorder;
    }

    // ---- Vehicle types ----
    public async Task<IReadOnlyList<VehicleTypeSummary>> ListVehicleTypesAsync(bool activeOnly, CancellationToken cancellationToken = default)
    {
        var types = await _masters.ListVehicleTypesAsync(_session.ClientId, cancellationToken).ConfigureAwait(false);
        return types.Where(t => !activeOnly || t.IsActive).OrderBy(t => t.Name, StringComparer.CurrentCulture).Select(VehicleTypeSummary.From).ToList();
    }

    public async Task<VehicleTypeSummary> SaveVehicleTypeAsync(Guid? id, int expectedRevision, string code, string name, decimal? defaultTareKg, CancellationToken cancellationToken = default)
    {
        _recorder.Require(Permission.ManageMasters);
        var tare = ToWeight(defaultTareKg);
        var now = _recorder.Now;
        VehicleType type;
        string? previous = null;
        if (id is { } existingId)
        {
            type = await _masters.FindVehicleTypeAsync(_session.ClientId, existingId, cancellationToken).ConfigureAwait(false)
                ?? throw new NotFoundException("Vehicle type", existingId);
            ChangeRecorder.EnsureRevision(VehicleTypeEntityType, existingId, expectedRevision, type.Revision);
            previous = ChangeRecorder.Snapshot(VehicleTypeSummary.From(type));
            type.Update(name, tare, now);
        }
        else
        {
            type = VehicleType.Create(Entity.NewId(), _session.ClientId, code, name, tare, now);
            var all = await _masters.ListVehicleTypesAsync(_session.ClientId, cancellationToken).ConfigureAwait(false);
            if (all.Any(t => t.Code == type.Code))
            {
                throw new DomainException("vehicle_type.code_taken", $"Vehicle type code {type.Code} is already in use.");
            }

            _masters.Add(type);
        }

        await SaveAsync(previous is null ? AuditAction.MasterCreated : AuditAction.MasterUpdated, VehicleTypeEntityType, type.Id, type.Revision, previous, VehicleTypeSummary.From(type), now, cancellationToken).ConfigureAwait(false);
        return VehicleTypeSummary.From(type);
    }

    // ---- Vehicles ----
    public async Task<IReadOnlyList<VehicleSummary>> ListVehiclesAsync(bool availableHereOnly, CancellationToken cancellationToken = default)
    {
        var types = (await _masters.ListVehicleTypesAsync(_session.ClientId, cancellationToken).ConfigureAwait(false)).ToDictionary(t => t.Id);
        var vehicles = await _masters.ListVehiclesAsync(_session.ClientId, cancellationToken).ConfigureAwait(false);
        return vehicles
            .Where(v => !availableHereOnly || v.IsAvailableAt(_session.SiteId))
            .OrderBy(v => v.Number.Value, StringComparer.Ordinal)
            .Select(v => Summarize(v, types.GetValueOrDefault(v.VehicleTypeId)))
            .ToList();
    }

    public async Task<VehicleSummary> SaveVehicleAsync(Guid? id, int expectedRevision, VehicleInput input, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        _recorder.Require(Permission.ManageMasters);
        var type = await _masters.FindVehicleTypeAsync(_session.ClientId, input.VehicleTypeId, cancellationToken).ConfigureAwait(false)
            ?? throw new NotFoundException("Vehicle type", input.VehicleTypeId);
        var number = VehicleNumber.Parse(input.Number);
        var tare = ToWeight(input.StoredTareKg);
        var now = _recorder.Now;

        Vehicle vehicle;
        string? previous = null;
        if (id is { } existingId)
        {
            vehicle = await LoadVehicleAsync(existingId, expectedRevision, cancellationToken).ConfigureAwait(false);
            previous = ChangeRecorder.Snapshot(Summarize(vehicle, type));
            vehicle.Update(type.Id, input.DriverName, input.DriverMobile, input.Owner, now);
            if (vehicle.StoredTare != tare)
            {
                vehicle.SetStoredTare(tare, now);
            }
        }
        else
        {
            if (await _masters.FindVehicleByNumberAsync(_session.ClientId, number, cancellationToken).ConfigureAwait(false) is not null)
            {
                throw new DomainException("vehicle.number_taken", $"Vehicle {number} is already registered.");
            }

            vehicle = Vehicle.Create(Entity.NewId(), _session.ClientId, number, type.Id, input.DriverName, input.DriverMobile, input.Owner, tare, now);
            _masters.Add(vehicle);
        }

        if (vehicle.DefaultMaterialId != input.DefaultMaterialId)
        {
            vehicle.SetDefaultMaterial(input.DefaultMaterialId, now);
        }

        var summary = Summarize(vehicle, type);
        await SaveAsync(previous is null ? AuditAction.MasterCreated : AuditAction.MasterUpdated, VehicleEntityType, vehicle.Id, vehicle.Revision, previous, summary, now, cancellationToken).ConfigureAwait(false);
        return summary;
    }

    public async Task<VehicleSummary> SetVehicleActiveAsync(Guid id, int expectedRevision, bool active, CancellationToken cancellationToken = default)
    {
        _recorder.Require(Permission.ManageMasters);
        var vehicle = await LoadVehicleAsync(id, expectedRevision, cancellationToken).ConfigureAwait(false);
        var type = await _masters.FindVehicleTypeAsync(_session.ClientId, vehicle.VehicleTypeId, cancellationToken).ConfigureAwait(false);
        var previous = ChangeRecorder.Snapshot(Summarize(vehicle, type));
        var now = _recorder.Now;
        vehicle.SetActive(active, now);
        var summary = Summarize(vehicle, type);
        await SaveAsync(AuditAction.MasterActivationChanged, VehicleEntityType, vehicle.Id, vehicle.Revision, previous, summary, now, cancellationToken).ConfigureAwait(false);
        return summary;
    }

    // ---- Sources and destinations ----
    public async Task<IReadOnlyList<SourceSummary>> ListSourcesAsync(bool availableHereOnly, CancellationToken cancellationToken = default)
    {
        var items = await _masters.ListSourcesAsync(_session.ClientId, cancellationToken).ConfigureAwait(false);
        return items.Where(s => !availableHereOnly || s.IsAvailableAt(_session.SiteId))
            .OrderBy(s => s.Name, StringComparer.CurrentCulture)
            .Select(s => new SourceSummary(s.Id, s.Code, s.Name, s.Location, s.IsActive, s.Revision))
            .ToList();
    }

    public async Task<SourceSummary> SaveSourceAsync(Guid? id, int expectedRevision, string code, string name, string? location, CancellationToken cancellationToken = default)
    {
        _recorder.Require(Permission.ManageMasters);
        var now = _recorder.Now;
        Source source;
        string? previous = null;
        if (id is { } existingId)
        {
            source = await _masters.FindSourceAsync(_session.ClientId, existingId, cancellationToken).ConfigureAwait(false)
                ?? throw new NotFoundException("Source", existingId);
            ChangeRecorder.EnsureRevision(SourceEntityType, existingId, expectedRevision, source.Revision);
            previous = ChangeRecorder.Snapshot(new { source.Code, source.Name, source.Location });
            source.Update(name, location, source.SiteIds, now);
        }
        else
        {
            source = Source.Create(Entity.NewId(), _session.ClientId, code, name, location, null, now);
            if ((await _masters.ListSourcesAsync(_session.ClientId, cancellationToken).ConfigureAwait(false)).Any(s => s.Code == source.Code))
            {
                throw new DomainException("source.code_taken", $"Source code {source.Code} is already in use.");
            }

            _masters.Add(source);
        }

        var summary = new SourceSummary(source.Id, source.Code, source.Name, source.Location, source.IsActive, source.Revision);
        await SaveAsync(previous is null ? AuditAction.MasterCreated : AuditAction.MasterUpdated, SourceEntityType, source.Id, source.Revision, previous, summary, now, cancellationToken).ConfigureAwait(false);
        return summary;
    }

    public async Task<IReadOnlyList<DestinationSummary>> ListDestinationsAsync(bool availableHereOnly, CancellationToken cancellationToken = default)
    {
        var items = await _masters.ListDestinationsAsync(_session.ClientId, cancellationToken).ConfigureAwait(false);
        return items.Where(d => !availableHereOnly || d.IsAvailableAt(_session.SiteId))
            .OrderByDescending(d => d.IsDefault).ThenBy(d => d.Name, StringComparer.CurrentCulture)
            .Select(d => new DestinationSummary(d.Id, d.Code, d.Name, d.Location, d.IsDefault, d.IsActive, d.Revision))
            .ToList();
    }

    public async Task<DestinationSummary> SaveDestinationAsync(Guid? id, int expectedRevision, string code, string name, string? location, bool isDefault, CancellationToken cancellationToken = default)
    {
        _recorder.Require(Permission.ManageMasters);
        var now = _recorder.Now;
        var all = await _masters.ListDestinationsAsync(_session.ClientId, cancellationToken).ConfigureAwait(false);
        Destination destination;
        string? previous = null;
        if (id is { } existingId)
        {
            destination = all.FirstOrDefault(d => d.Id == existingId) ?? throw new NotFoundException("Destination", existingId);
            ChangeRecorder.EnsureRevision(DestinationEntityType, existingId, expectedRevision, destination.Revision);
            previous = ChangeRecorder.Snapshot(new { destination.Code, destination.Name, destination.Location, destination.IsDefault });
            destination.Update(name, location, isDefault, destination.SiteIds, now);
        }
        else
        {
            destination = Destination.Create(Entity.NewId(), _session.ClientId, code, name, location, isDefault, null, now);
            if (all.Any(d => d.Code == destination.Code))
            {
                throw new DomainException("destination.code_taken", $"Destination code {destination.Code} is already in use.");
            }

            _masters.Add(destination);
        }

        // Only one default destination per client.
        if (destination.IsDefault)
        {
            foreach (var other in all.Where(d => d.Id != destination.Id))
            {
                other.ClearDefault(now);
            }
        }

        var summary = new DestinationSummary(destination.Id, destination.Code, destination.Name, destination.Location, destination.IsDefault, destination.IsActive, destination.Revision);
        await SaveAsync(previous is null ? AuditAction.MasterCreated : AuditAction.MasterUpdated, DestinationEntityType, destination.Id, destination.Revision, previous, summary, now, cancellationToken).ConfigureAwait(false);
        return summary;
    }

    private async Task<Vehicle> LoadVehicleAsync(Guid id, int expectedRevision, CancellationToken cancellationToken)
    {
        var vehicle = await _masters.FindVehicleAsync(_session.ClientId, id, cancellationToken).ConfigureAwait(false)
            ?? throw new NotFoundException("Vehicle", id);
        ChangeRecorder.EnsureRevision(VehicleEntityType, id, expectedRevision, vehicle.Revision);
        return vehicle;
    }

    private async Task SaveAsync<T>(AuditAction action, string entityType, Guid id, int revision, string? previous, T current, DateTimeOffset now, CancellationToken cancellationToken)
    {
        _recorder.Record(action, _session.ClientId, null, entityType, id, revision, previous, ChangeRecorder.Snapshot(current), null, now);
        await _unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    internal static VehicleSummary Summarize(Vehicle v, VehicleType? type) => new(
        v.Id,
        v.Number.Value,
        v.VehicleTypeId,
        type?.Name ?? "(unknown type)",
        v.DriverName,
        v.DriverMobile,
        v.Owner,
        v.StoredTare?.Kilograms,
        v.EffectiveTare(type)?.Kilograms,
        v.TareRecordedAtUtc,
        v.IsActive,
        v.Revision,
        v.DefaultMaterialId);

    private static Weight? ToWeight(decimal? kilograms) => kilograms is { } kg && kg > 0 ? Weight.FromKilograms(kg) : null;
}
