using MRF.Weighment.Application.Abstractions;
using MRF.Weighment.Application.Common;
using MRF.Weighment.Application.Configuration;
using MRF.Weighment.Application.Tenancy;
using MRF.Weighment.ClientConfiguration;
using MRF.Weighment.Domain.Auditing;
using MRF.Weighment.Domain.Common;
using MRF.Weighment.Domain.Security;
using MRF.Weighment.Domain.Tenancy;

namespace MRF.Weighment.Application.Security;

public sealed record ProvisioningRequest(
    string ClientCode,
    string ClientName,
    PostalAddress ClientAddress,
    ContactDetails ClientContact,
    License License,
    string SiteCode,
    string SiteName,
    PostalAddress SiteAddress,
    string SiteTimeZoneId,
    string InstallationCode,
    string MachineName,
    string AdminUsername,
    string AdminDisplayName,
    string AdminPassword);

/// <summary>
/// One-time first-run setup of an empty local database: client, site, this installation and
/// the first Client Admin, all in one transaction.
///
/// Phase 7 replaces the manually entered client/site/licence data with a registration package
/// issued by the cloud (cloud-assigned ids), but the local steps stay the same.
/// </summary>
public sealed class InstallationProvisioningService
{
    private readonly SessionState _session;
    private readonly IInstallationIdentityStore _identity;
    private readonly IClientRepository _clients;
    private readonly ISiteRepository _sites;
    private readonly IInstallationRepository _installations;
    private readonly IUserRepository _users;
    private readonly IConfigurationRepository _configurations;
    private readonly IPasswordHasher _hasher;
    private readonly IUnitOfWork _unitOfWork;
    private readonly ChangeRecorder _recorder;

    public InstallationProvisioningService(
        SessionState session,
        IInstallationIdentityStore identity,
        IClientRepository clients,
        ISiteRepository sites,
        IInstallationRepository installations,
        IUserRepository users,
        IConfigurationRepository configurations,
        IPasswordHasher hasher,
        IUnitOfWork unitOfWork,
        ChangeRecorder recorder)
    {
        _session = session;
        _identity = identity;
        _clients = clients;
        _sites = sites;
        _installations = installations;
        _users = users;
        _configurations = configurations;
        _hasher = hasher;
        _unitOfWork = unitOfWork;
        _recorder = recorder;
    }

    /// <summary>At startup: loads this database's installation identity into the session. False if not provisioned yet.</summary>
    public async Task<bool> LoadExistingAsync(CancellationToken cancellationToken = default)
    {
        var identity = await _identity.GetAsync(cancellationToken).ConfigureAwait(false);
        if (identity is null)
        {
            return false;
        }

        _session.SetInstallation(identity);
        return true;
    }

    public async Task<InstallationIdentity> ProvisionAsync(ProvisioningRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (await _identity.GetAsync(cancellationToken).ConfigureAwait(false) is not null)
        {
            throw new DomainException("installation.already_provisioned", "This installation is already set up.");
        }

        var now = _recorder.Now;
        var client = Client.Register(Entity.NewId(), request.ClientCode, request.ClientName, request.ClientAddress, request.ClientContact, request.License, now);
        // Copy: value objects are mapped as owned types and must not be shared between two owners.
        var site = Site.Create(Entity.NewId(), client.Id, request.SiteCode, request.SiteName, request.SiteAddress with { }, request.SiteTimeZoneId, now);
        var installation = Installation.Register(Entity.NewId(), site, request.InstallationCode, request.MachineName, now);
        var profile = ClientConfigurationProfile.CreateDefault(client.Id);

        var username = User.NormalizeUsername(request.AdminUsername);
        PasswordPolicy.EnsureAcceptable(request.AdminPassword, username, profile.Defaults.Security);
        // The admin chose this password just now, so no forced change.
        var admin = User.Create(Entity.NewId(), client.Id, username, request.AdminDisplayName, UserRole.ClientAdmin, _hasher.Hash(request.AdminPassword), null, now, mustChangePassword: false);

        var identity = new InstallationIdentity(client.Id, site.Id, installation.Id, now);

        _clients.Add(client);
        _sites.Add(site);
        _installations.Add(installation);
        _configurations.Save(profile);
        _users.Add(admin);
        _identity.Set(identity);

        _recorder.RecordAs(admin.Id, AuditAction.ClientRegistered, client.Id, null, ClientAdministrationService.EntityType, client.Id, client.Revision, null, ChangeRecorder.Snapshot(ClientSummary.From(client)), "Local provisioning", now);
        _recorder.RecordAs(admin.Id, AuditAction.ConfigurationChanged, client.Id, null, ConfigurationService.EntityType, client.Id, profile.Revision, null, ConfigurationJson.Serialize(profile), "Initial default configuration", now);
        _recorder.RecordAs(admin.Id, AuditAction.SiteCreated, client.Id, site.Id, SiteManagementService.EntityType, site.Id, site.Revision, null, ChangeRecorder.Snapshot(SiteSummary.From(site)), "Local provisioning", now);
        _recorder.RecordAs(admin.Id, AuditAction.InstallationProvisioned, client.Id, site.Id, "installation", installation.Id, installation.Revision, null, ChangeRecorder.Snapshot(new { installation.Code, installation.MachineName }), null, now);
        _recorder.RecordAs(admin.Id, AuditAction.UserCreated, client.Id, null, AuthenticationService.UserEntityType, admin.Id, admin.Revision, null, ChangeRecorder.Snapshot(UserSummary.From(admin)), "First Client Admin", now);

        await _unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        _session.SetInstallation(identity);
        return identity;
    }
}
