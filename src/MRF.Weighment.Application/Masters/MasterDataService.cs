using MRF.Weighment.Application.Abstractions;
using MRF.Weighment.Application.Common;
using MRF.Weighment.Application.Errors;
using MRF.Weighment.Domain.Auditing;
using MRF.Weighment.Domain.Common;
using MRF.Weighment.Domain.Masters;
using MRF.Weighment.Domain.Security;

namespace MRF.Weighment.Application.Masters;

public sealed record MaterialInput(string Code, string Name, string? Category, IReadOnlyList<Guid> SiteIds);

public sealed record PartyInput(string Code, string Name, PartyRoles Roles, string? Phone, string? Address, string? TaxId, IReadOnlyList<Guid> SiteIds);

public sealed record MaterialSummary(Guid Id, string Code, string Name, string? Category, IReadOnlyList<Guid> SiteIds, bool IsActive, int Revision)
{
    public static MaterialSummary From(Material m)
    {
        ArgumentNullException.ThrowIfNull(m);
        return new(m.Id, m.Code, m.Name, m.Category, m.SiteIds, m.IsActive, m.Revision);
    }

    public override string ToString() => $"{Code} – {Name}";
}

public sealed record PartySummary(Guid Id, string Code, string Name, PartyRoles Roles, string? Phone, string? Address, string? TaxId, IReadOnlyList<Guid> SiteIds, bool IsActive, int Revision)
{
    public static PartySummary From(Party p)
    {
        ArgumentNullException.ThrowIfNull(p);
        return new(p.Id, p.Code, p.Name, p.Roles, p.Phone, p.Address, p.TaxId, p.SiteIds, p.IsActive, p.Revision);
    }

    public override string ToString() => $"{Code} – {Name}";
}

/// <summary>
/// Materials and suppliers/customers of the signed-in client. Reading the lists usable at this
/// site needs only a signed-in user; changing masters needs <see cref="Permission.ManageMasters"/>.
/// </summary>
public sealed class MasterDataService
{
    public const string MaterialEntityType = "material";
    public const string PartyEntityType = "party";

    private readonly ISessionContext _session;
    private readonly IMasterRepository _masters;
    private readonly ISiteRepository _sites;
    private readonly IUnitOfWork _unitOfWork;
    private readonly ChangeRecorder _recorder;

    public MasterDataService(ISessionContext session, IMasterRepository masters, ISiteRepository sites, IUnitOfWork unitOfWork, ChangeRecorder recorder)
    {
        _session = session;
        _masters = masters;
        _sites = sites;
        _unitOfWork = unitOfWork;
        _recorder = recorder;
    }

    /// <summary>All materials (including inactive) for administration.</summary>
    public async Task<IReadOnlyList<MaterialSummary>> ListMaterialsAsync(CancellationToken cancellationToken = default)
    {
        _recorder.Require(Permission.ManageMasters);
        var items = await _masters.ListMaterialsAsync(_session.ClientId, cancellationToken).ConfigureAwait(false);
        return items.OrderBy(m => m.Code, StringComparer.Ordinal).Select(MaterialSummary.From).ToList();
    }

    /// <summary>Active materials usable at the current site, for weighment entry.</summary>
    public async Task<IReadOnlyList<MaterialSummary>> ListAvailableMaterialsAsync(CancellationToken cancellationToken = default)
    {
        var items = await _masters.ListMaterialsAsync(_session.ClientId, cancellationToken).ConfigureAwait(false);
        return items.Where(m => m.IsAvailableAt(_session.SiteId)).OrderBy(m => m.Name, StringComparer.CurrentCulture).Select(MaterialSummary.From).ToList();
    }

    public async Task<IReadOnlyList<PartySummary>> ListPartiesAsync(CancellationToken cancellationToken = default)
    {
        _recorder.Require(Permission.ManageMasters);
        var items = await _masters.ListPartiesAsync(_session.ClientId, cancellationToken).ConfigureAwait(false);
        return items.OrderBy(p => p.Code, StringComparer.Ordinal).Select(PartySummary.From).ToList();
    }

    /// <summary>Active parties usable at the current site, optionally only those valid for a direction.</summary>
    public async Task<IReadOnlyList<PartySummary>> ListAvailablePartiesAsync(Domain.Weighing.WeighmentDirection? direction = null, CancellationToken cancellationToken = default)
    {
        var items = await _masters.ListPartiesAsync(_session.ClientId, cancellationToken).ConfigureAwait(false);
        return items
            .Where(p => p.IsAvailableAt(_session.SiteId) && (direction is null || p.CanBeUsedFor(direction.Value)))
            .OrderBy(p => p.Name, StringComparer.CurrentCulture)
            .Select(PartySummary.From)
            .ToList();
    }

    public async Task<MaterialSummary> CreateMaterialAsync(MaterialInput input, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        _recorder.Require(Permission.ManageMasters);
        await EnsureSitesAsync(input.SiteIds, cancellationToken).ConfigureAwait(false);

        var now = _recorder.Now;
        var material = Material.Create(Entity.NewId(), _session.ClientId, input.Code, input.Name, input.Category, input.SiteIds, now);
        if (await _masters.MaterialCodeExistsAsync(_session.ClientId, material.Code, cancellationToken).ConfigureAwait(false))
        {
            throw new DomainException("material.code_taken", $"Material code {material.Code} is already in use.");
        }

        _masters.Add(material);
        _recorder.Record(AuditAction.MasterCreated, material.ClientId, null, MaterialEntityType, material.Id, material.Revision, null, ChangeRecorder.Snapshot(MaterialSummary.From(material)), null, now);
        await _unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return MaterialSummary.From(material);
    }

    public async Task<MaterialSummary> UpdateMaterialAsync(Guid id, int expectedRevision, MaterialInput input, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        _recorder.Require(Permission.ManageMasters);
        await EnsureSitesAsync(input.SiteIds, cancellationToken).ConfigureAwait(false);

        var material = await LoadMaterialAsync(id, expectedRevision, cancellationToken).ConfigureAwait(false);
        var previous = ChangeRecorder.Snapshot(MaterialSummary.From(material));
        var now = _recorder.Now;
        material.Update(input.Name, input.Category, input.SiteIds, now);

        _recorder.Record(AuditAction.MasterUpdated, material.ClientId, null, MaterialEntityType, material.Id, material.Revision, previous, ChangeRecorder.Snapshot(MaterialSummary.From(material)), null, now);
        await _unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return MaterialSummary.From(material);
    }

    public async Task<MaterialSummary> SetMaterialActiveAsync(Guid id, int expectedRevision, bool active, CancellationToken cancellationToken = default)
    {
        _recorder.Require(Permission.ManageMasters);
        var material = await LoadMaterialAsync(id, expectedRevision, cancellationToken).ConfigureAwait(false);
        var previous = ChangeRecorder.Snapshot(MaterialSummary.From(material));
        var now = _recorder.Now;
        material.SetActive(active, now);

        _recorder.Record(AuditAction.MasterActivationChanged, material.ClientId, null, MaterialEntityType, material.Id, material.Revision, previous, ChangeRecorder.Snapshot(MaterialSummary.From(material)), null, now);
        await _unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return MaterialSummary.From(material);
    }

    public async Task<PartySummary> CreatePartyAsync(PartyInput input, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        _recorder.Require(Permission.ManageMasters);
        await EnsureSitesAsync(input.SiteIds, cancellationToken).ConfigureAwait(false);

        var now = _recorder.Now;
        var party = Party.Create(Entity.NewId(), _session.ClientId, input.Code, input.Name, input.Roles, input.Phone, input.Address, input.TaxId, input.SiteIds, now);
        if (await _masters.PartyCodeExistsAsync(_session.ClientId, party.Code, cancellationToken).ConfigureAwait(false))
        {
            throw new DomainException("party.code_taken", $"Supplier/customer code {party.Code} is already in use.");
        }

        _masters.Add(party);
        _recorder.Record(AuditAction.MasterCreated, party.ClientId, null, PartyEntityType, party.Id, party.Revision, null, ChangeRecorder.Snapshot(PartySummary.From(party)), null, now);
        await _unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return PartySummary.From(party);
    }

    public async Task<PartySummary> UpdatePartyAsync(Guid id, int expectedRevision, PartyInput input, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        _recorder.Require(Permission.ManageMasters);
        await EnsureSitesAsync(input.SiteIds, cancellationToken).ConfigureAwait(false);

        var party = await LoadPartyAsync(id, expectedRevision, cancellationToken).ConfigureAwait(false);
        var previous = ChangeRecorder.Snapshot(PartySummary.From(party));
        var now = _recorder.Now;
        party.Update(input.Name, input.Roles, input.Phone, input.Address, input.TaxId, input.SiteIds, now);

        _recorder.Record(AuditAction.MasterUpdated, party.ClientId, null, PartyEntityType, party.Id, party.Revision, previous, ChangeRecorder.Snapshot(PartySummary.From(party)), null, now);
        await _unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return PartySummary.From(party);
    }

    public async Task<PartySummary> SetPartyActiveAsync(Guid id, int expectedRevision, bool active, CancellationToken cancellationToken = default)
    {
        _recorder.Require(Permission.ManageMasters);
        var party = await LoadPartyAsync(id, expectedRevision, cancellationToken).ConfigureAwait(false);
        var previous = ChangeRecorder.Snapshot(PartySummary.From(party));
        var now = _recorder.Now;
        party.SetActive(active, now);

        _recorder.Record(AuditAction.MasterActivationChanged, party.ClientId, null, PartyEntityType, party.Id, party.Revision, previous, ChangeRecorder.Snapshot(PartySummary.From(party)), null, now);
        await _unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return PartySummary.From(party);
    }

    private async Task<Material> LoadMaterialAsync(Guid id, int expectedRevision, CancellationToken cancellationToken)
    {
        var material = await _masters.FindMaterialAsync(_session.ClientId, id, cancellationToken).ConfigureAwait(false)
            ?? throw new NotFoundException("Material", id);
        ChangeRecorder.EnsureRevision(MaterialEntityType, id, expectedRevision, material.Revision);
        return material;
    }

    private async Task<Party> LoadPartyAsync(Guid id, int expectedRevision, CancellationToken cancellationToken)
    {
        var party = await _masters.FindPartyAsync(_session.ClientId, id, cancellationToken).ConfigureAwait(false)
            ?? throw new NotFoundException("Party", id);
        ChangeRecorder.EnsureRevision(PartyEntityType, id, expectedRevision, party.Revision);
        return party;
    }

    private async Task EnsureSitesAsync(IReadOnlyList<Guid>? siteIds, CancellationToken cancellationToken)
    {
        foreach (var siteId in siteIds ?? [])
        {
            if (await _sites.FindAsync(_session.ClientId, siteId, cancellationToken).ConfigureAwait(false) is null)
            {
                throw new NotFoundException("Site", siteId);
            }
        }
    }
}
