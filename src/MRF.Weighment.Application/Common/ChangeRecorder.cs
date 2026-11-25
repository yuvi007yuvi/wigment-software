using System.Text.Json;
using MRF.Weighment.Application.Abstractions;
using MRF.Weighment.Application.Errors;
using MRF.Weighment.Domain.Auditing;
using MRF.Weighment.Domain.Common;
using MRF.Weighment.Domain.Security;

namespace MRF.Weighment.Application.Common;

/// <summary>
/// Shared plumbing for use cases: permission checks, and writing the audit entry and the
/// sync outbox item for a change. Both are staged in the caller's unit of work.
/// </summary>
public sealed class ChangeRecorder
{
    private static readonly JsonSerializerOptions SnapshotJson = new() { WriteIndented = false };

    private readonly ISessionContext _session;
    private readonly IAuditLog _audit;
    private readonly ISyncOutbox _outbox;
    private readonly IClock _clock;

    public ChangeRecorder(ISessionContext session, IAuditLog audit, ISyncOutbox outbox, IClock clock)
    {
        _session = session;
        _audit = audit;
        _outbox = outbox;
        _clock = clock;
    }

    public DateTimeOffset Now => _clock.UtcNow;

    public void Require(Permission permission)
    {
        if (!_session.Permissions.Contains(permission))
        {
            throw new AccessDeniedException(permission);
        }
    }

    public static string Snapshot<T>(T value) => JsonSerializer.Serialize(value, SnapshotJson);

    public static void EnsureRevision(string entityType, Guid id, int expected, int actual)
    {
        if (expected != actual)
        {
            throw new ConcurrencyException(entityType, id, expected, actual);
        }
    }

    public void Record(
        AuditAction action,
        Guid clientId,
        Guid? siteId,
        string entityType,
        Guid entityId,
        int revision,
        string? previous,
        string? current,
        string? reason,
        DateTimeOffset atUtc) =>
        RecordAs(_session.UserId, action, clientId, siteId, entityType, entityId, revision, previous, current, reason, atUtc);

    /// <summary>Records a change on behalf of an explicit user (sign-in, provisioning) rather than the session user.</summary>
    public void RecordAs(
        Guid userId,
        AuditAction action,
        Guid clientId,
        Guid? siteId,
        string entityType,
        Guid entityId,
        int revision,
        string? previous,
        string? current,
        string? reason,
        DateTimeOffset atUtc,
        bool enqueueSync = true)
    {
        _audit.Add(new AuditEntry(
            Entity.NewId(),
            clientId,
            siteId,
            userId,
            atUtc,
            action,
            entityType,
            entityId,
            previous,
            current,
            reason));

        if (!enqueueSync)
        {
            return;
        }

        _outbox.Enqueue(new SyncOutboxItem(
            Entity.NewId(),
            clientId,
            entityType,
            entityId,
            revision,
            SyncOperation.Upsert,
            atUtc));
    }
}
