using System.Globalization;
using MRF.Weighment.Application.Abstractions;
using MRF.Weighment.Application.Common;
using MRF.Weighment.Application.Masters;
using MRF.Weighment.Domain.Common;
using MRF.Weighment.Domain.Security;

namespace MRF.Weighment.Application.Weighing;

/// <summary>A weighbridge sheet sent by the Super Admin to replace the slips of some days on this PC.</summary>
public sealed record RemoteSlipImportCommand(Guid CommandId, SlipImportRequest Request, IReadOnlyList<string[]> Rows);

/// <summary>
/// Applies a sheet sent from the cloud with the same rules as <see cref="SlipImportService"/> on this PC, as the
/// cloud sync service because nobody is signed in. A copy of the database is saved first. Every audit entry it
/// makes carries the request id, so a request is never applied twice.
/// </summary>
public sealed class RemoteSlipImportHandler
{
    private readonly ISlipImportStore _store;
    private readonly IWeighmentRepository _weighments;
    private readonly IMasterRepository _masters;
    private readonly ISiteRepository _sites;
    private readonly IInstallationRepository _installations;
    private readonly IConfigurationRepository _configurations;
    private readonly ISlipCounterRepository _counters;
    private readonly ISiteRulesProvider _rules;
    private readonly IUnitOfWork _unitOfWork;
    private readonly IAuditLog _audit;
    private readonly ISyncOutbox _outbox;
    private readonly IClock _clock;

    public RemoteSlipImportHandler(
        ISlipImportStore store,
        IWeighmentRepository weighments,
        IMasterRepository masters,
        ISiteRepository sites,
        IInstallationRepository installations,
        IConfigurationRepository configurations,
        ISlipCounterRepository counters,
        ISiteRulesProvider rules,
        IUnitOfWork unitOfWork,
        IAuditLog audit,
        ISyncOutbox outbox,
        IClock clock)
    {
        _store = store;
        _weighments = weighments;
        _masters = masters;
        _sites = sites;
        _installations = installations;
        _configurations = configurations;
        _counters = counters;
        _rules = rules;
        _unitOfWork = unitOfWork;
        _audit = audit;
        _outbox = outbox;
        _clock = clock;
    }

    /// <summary>The text every audit entry of a request carries.</summary>
    public static string ReasonFor(Guid commandId) => "[import " + commandId.ToString("N") + "]";

    /// <summary>Returns a short result for the Super Admin. Throws <see cref="DomainException"/> when nothing could be changed.</summary>
    public async Task<string> ApplyAsync(Guid clientId, Guid siteId, Guid installationId, RemoteSlipImportCommand command, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        var session = new CloudSyncSession(clientId, siteId, installationId);
        var recorder = new ChangeRecorder(session, _audit, _outbox, _clock);
        var service = new SlipImportService(
            session, _store, _weighments, _masters, _sites, _installations, _configurations, _counters, _rules, _unitOfWork, recorder,
            new MasterDataService(session, _masters, _sites, _unitOfWork, recorder),
            new FleetService(session, _masters, _unitOfWork, recorder))
        {
            RequestTag = ReasonFor(command.CommandId),
        };

        // Refuse a bad sheet before anything is written, then keep a copy of the data as it was.
        await service.PreviewAsync(command.Rows, command.Request, cancellationToken).ConfigureAwait(false);
        await _store.SaveSafetyCopyAsync("before-import-" + command.CommandId.ToString("N"), cancellationToken).ConfigureAwait(false);
        var done = await service.ImportAsync(command.Rows, command.Request, cancellationToken).ConfigureAwait(false);

        return string.Create(
            CultureInfo.InvariantCulture,
            $"Removed {done.Removed}, added {done.Added} (slip {done.FirstNumber} to {done.LastNumber}), renumbered {done.LaterSlipsRenumbered}.");
    }

    /// <summary>The acting identity for a sheet from the cloud: only what replacing slips needs.</summary>
    private sealed class CloudSyncSession(Guid clientId, Guid siteId, Guid installationId) : ISessionContext
    {
        public Guid UserId => WellKnownUsers.CloudSync;

        public Guid ClientId => clientId;

        public Guid SiteId => siteId;

        public Guid InstallationId => installationId;

        public UserRole Role => UserRole.ClientAdmin;

        public IReadOnlySet<Permission> Permissions { get; } = new HashSet<Permission> { Permission.ManageClientSettings, Permission.ManageMasters };
    }
}
