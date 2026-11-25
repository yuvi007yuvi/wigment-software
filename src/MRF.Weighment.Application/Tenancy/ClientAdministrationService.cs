using MRF.Weighment.Application.Abstractions;
using MRF.Weighment.Application.Common;
using MRF.Weighment.Application.Errors;
using MRF.Weighment.ClientConfiguration;
using MRF.Weighment.Domain.Auditing;
using MRF.Weighment.Domain.Common;
using MRF.Weighment.Domain.Security;
using MRF.Weighment.Domain.Tenancy;

namespace MRF.Weighment.Application.Tenancy;

public sealed record RegisterClientCommand(string Code, string Name, PostalAddress Address, ContactDetails Contact, License License);

public sealed record ClientSummary(
    Guid Id,
    string Code,
    string Name,
    ClientStatus Status,
    LicenseStatus LicenseStatus,
    DateOnly? LicenseValidUntil,
    int MaxInstallations,
    bool HasLogo,
    int Revision)
{
    public static ClientSummary From(Client client)
    {
        ArgumentNullException.ThrowIfNull(client);
        return new(
            client.Id,
            client.Code,
            client.Name,
            client.Status,
            client.License.Status,
            client.License.ValidUntil,
            client.License.MaxInstallations,
            client.Logo is not null,
            client.Revision);
    }
}

/// <summary>
/// Client lifecycle. Registration, status and licence changes are Super Admin operations
/// (platform-wide); profile and logo changes are for the client's own Client Admin.
/// </summary>
public sealed class ClientAdministrationService
{
    public const string EntityType = "client";

    private readonly ISessionContext _session;
    private readonly IClientRepository _clients;
    private readonly IConfigurationRepository _configurations;
    private readonly IUnitOfWork _unitOfWork;
    private readonly ChangeRecorder _recorder;

    public ClientAdministrationService(
        ISessionContext session,
        IClientRepository clients,
        IConfigurationRepository configurations,
        IUnitOfWork unitOfWork,
        ChangeRecorder recorder)
    {
        _session = session;
        _clients = clients;
        _configurations = configurations;
        _unitOfWork = unitOfWork;
        _recorder = recorder;
    }

    public async Task<ClientSummary> RegisterAsync(RegisterClientCommand command, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        _recorder.Require(Permission.ManageClients);

        var now = _recorder.Now;
        var client = Client.Register(Entity.NewId(), command.Code, command.Name, command.Address, command.Contact, command.License, now);
        if (await _clients.CodeExistsAsync(client.Code, cancellationToken).ConfigureAwait(false))
        {
            throw new DomainException("client.code_taken", $"Client code {client.Code} is already in use.");
        }

        var profile = ClientConfigurationProfile.CreateDefault(client.Id);
        _clients.Add(client);
        _configurations.Save(profile);

        _recorder.Record(AuditAction.ClientRegistered, client.Id, null, EntityType, client.Id, client.Revision, null, ChangeRecorder.Snapshot(ClientSummary.From(client)), null, now);
        _recorder.Record(AuditAction.ConfigurationChanged, client.Id, null, Configuration.ConfigurationService.EntityType, client.Id, profile.Revision, null, ConfigurationJson.Serialize(profile), "Initial default configuration", now);
        await _unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return ClientSummary.From(client);
    }

    public async Task<ClientSummary> ChangeStatusAsync(Guid clientId, int expectedRevision, ClientStatus status, string reason, CancellationToken cancellationToken = default)
    {
        _recorder.Require(Permission.ManageClients);
        RequireReason(reason);

        var client = await LoadAsync(clientId, expectedRevision, cancellationToken).ConfigureAwait(false);
        var previous = ChangeRecorder.Snapshot(ClientSummary.From(client));
        var now = _recorder.Now;
        client.ChangeStatus(status, now);
        return await SaveAsync(AuditAction.ClientStatusChanged, client, previous, reason, now, cancellationToken).ConfigureAwait(false);
    }

    public async Task<ClientSummary> ChangeLicenseAsync(Guid clientId, int expectedRevision, License license, string reason, CancellationToken cancellationToken = default)
    {
        _recorder.Require(Permission.ManageClients);
        RequireReason(reason);

        var client = await LoadAsync(clientId, expectedRevision, cancellationToken).ConfigureAwait(false);
        var previous = ChangeRecorder.Snapshot(ClientSummary.From(client));
        var now = _recorder.Now;
        client.ChangeLicense(license, now);
        return await SaveAsync(AuditAction.ClientLicenseChanged, client, previous, reason, now, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Client Admin: update the signed-in client's own company details.</summary>
    public async Task<ClientSummary> UpdateOwnProfileAsync(int expectedRevision, string name, PostalAddress address, ContactDetails contact, CancellationToken cancellationToken = default)
    {
        _recorder.Require(Permission.ManageClientSettings);

        var client = await LoadAsync(_session.ClientId, expectedRevision, cancellationToken).ConfigureAwait(false);
        var previous = ChangeRecorder.Snapshot(ProfileSnapshot.From(client));
        var now = _recorder.Now;
        client.UpdateProfile(name, address, contact, now);

        _recorder.Record(AuditAction.ClientProfileChanged, client.Id, null, EntityType, client.Id, client.Revision, previous, ChangeRecorder.Snapshot(ProfileSnapshot.From(client)), null, now);
        await _unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return ClientSummary.From(client);
    }

    /// <summary>Client Admin: set or (with null) remove the signed-in client's logo.</summary>
    public async Task<ClientSummary> SetOwnLogoAsync(int expectedRevision, byte[]? logoBytes, CancellationToken cancellationToken = default)
    {
        _recorder.Require(Permission.ManageClientSettings);

        var logo = logoBytes is null ? null : ClientLogo.FromBytes(logoBytes);
        var client = await LoadAsync(_session.ClientId, expectedRevision, cancellationToken).ConfigureAwait(false);
        var previous = ChangeRecorder.Snapshot(ClientSummary.From(client));
        var now = _recorder.Now;
        client.SetLogo(logo, now);

        var reason = logo is null ? "Logo removed" : $"Logo set ({logo.ContentType}, {logo.Content.Length} bytes)";
        return await SaveAsync(AuditAction.ClientProfileChanged, client, previous, reason, now, cancellationToken).ConfigureAwait(false);
    }

    private async Task<ClientSummary> SaveAsync(AuditAction action, Client client, string previous, string? reason, DateTimeOffset now, CancellationToken cancellationToken)
    {
        _recorder.Record(action, client.Id, null, EntityType, client.Id, client.Revision, previous, ChangeRecorder.Snapshot(ClientSummary.From(client)), reason, now);
        await _unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return ClientSummary.From(client);
    }

    private async Task<Client> LoadAsync(Guid clientId, int expectedRevision, CancellationToken cancellationToken)
    {
        // Non-super-admins can only ever reach their own client.
        if (!_session.Permissions.Contains(Permission.ManageClients) && clientId != _session.ClientId)
        {
            throw new NotFoundException("Client", clientId);
        }

        var client = await _clients.FindAsync(clientId, cancellationToken).ConfigureAwait(false)
            ?? throw new NotFoundException("Client", clientId);
        ChangeRecorder.EnsureRevision(EntityType, clientId, expectedRevision, client.Revision);
        return client;
    }

    private static void RequireReason(string reason)
    {
        if (string.IsNullOrWhiteSpace(reason))
        {
            throw new DomainException("client.reason_required", "A reason is required for this change.");
        }
    }

    private sealed record ProfileSnapshot(string Name, PostalAddress Address, ContactDetails Contact)
    {
        public static ProfileSnapshot From(Client c) => new(c.Name, c.Address, c.Contact);
    }
}
