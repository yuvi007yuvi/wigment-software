using MRF.Weighment.Domain.Common;

namespace MRF.Weighment.Domain.Auditing;

public enum AuditAction
{
    WeighmentCreated,
    WeighmentCompleted,
    WeighmentCancelled,
    WeightChanged,
    MaterialChanged,
    VehicleChanged,
    CorrectionRequested,
    CorrectionApproved,
    CorrectionRejected,
    SlipPrinted,
    SlipReprinted,
    UserLogin,
    UserLoginFailed,
    UserLogout,
    ConfigurationChanged,
    ClientRegistered,
    ClientProfileChanged,
    ClientStatusChanged,
    ClientLicenseChanged,
    SiteCreated,
    SiteUpdated,
    SiteActivationChanged,
    InstallationRegistered,
    InstallationRevoked,
    InstallationProvisioned,
    UserCreated,
    UserUpdated,
    UserActivationChanged,
    UserPasswordChanged,
    UserPasswordReset,
    MasterCreated,
    MasterUpdated,
    MasterActivationChanged,

    /// <summary>A slip was corrected after the fact (details and/or weights), ordered from the web.</summary>
    WeighmentAmended,

    /// <summary>A slip was removed completely, ordered from the web. The audit entry is what remains.</summary>
    WeighmentDeleted,
}

/// <summary>
/// Immutable audit record. Previous/new values are serialized snapshots (JSON) so the audit
/// trail is self-contained even if the source entity later changes.
/// </summary>
public sealed class AuditEntry : Entity, ITenantEntity
{
    private AuditEntry()
    {
        EntityType = string.Empty;
    }

    public AuditEntry(
        Guid id,
        Guid clientId,
        Guid? siteId,
        Guid userId,
        DateTimeOffset occurredAtUtc,
        AuditAction action,
        string entityType,
        Guid? entityId,
        string? previousValue,
        string? newValue,
        string? reason)
        : base(id)
    {
        if (clientId == Guid.Empty)
        {
            throw new DomainException("audit.client_required", "Audit entries require a client id.");
        }

        if (userId == Guid.Empty)
        {
            throw new DomainException("audit.user_required", "Audit entries require a user id.");
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(entityType);

        ClientId = clientId;
        SiteId = siteId;
        UserId = userId;
        OccurredAtUtc = occurredAtUtc;
        Action = action;
        EntityType = entityType;
        EntityId = entityId;
        PreviousValue = previousValue;
        NewValue = newValue;
        Reason = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim();
    }

    public Guid ClientId { get; private set; }

    public Guid? SiteId { get; private set; }

    public Guid UserId { get; private set; }

    public DateTimeOffset OccurredAtUtc { get; private set; }

    public AuditAction Action { get; private set; }

    public string EntityType { get; private set; }

    public Guid? EntityId { get; private set; }

    public string? PreviousValue { get; private set; }

    public string? NewValue { get; private set; }

    public string? Reason { get; private set; }
}
