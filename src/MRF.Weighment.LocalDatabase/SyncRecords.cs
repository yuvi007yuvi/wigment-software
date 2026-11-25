namespace MRF.Weighment.LocalDatabase;

/// <summary>Single row (id = 1): the state of cloud synchronization on this installation.</summary>
public sealed class SyncStatusRecord
{
    public const int SingletonId = 1;

    public int Id { get; set; } = SingletonId;

    public DateTimeOffset? LastSuccessUtc { get; set; }

    public DateTimeOffset? LastAttemptUtc { get; set; }

    public string? LastError { get; set; }

    /// <summary>Audit entries are uploaded in (occurred_at, id) order; this is the last one sent.</summary>
    public DateTimeOffset? AuditWatermarkUtc { get; set; }

    public Guid? AuditWatermarkId { get; set; }

    /// <summary>Highest configuration revision received from the cloud.</summary>
    public int ConfigurationRevisionPulled { get; set; }
}

/// <summary>A record the cloud refused to overwrite because it holds a different version (kept for review).</summary>
public sealed class SyncConflictRecord
{
    public Guid Id { get; set; }

    public string EntityType { get; set; } = string.Empty;

    public Guid EntityId { get; set; }

    public int Revision { get; set; }

    public string? Detail { get; set; }

    public DateTimeOffset DetectedAtUtc { get; set; }
}

/// <summary>Upload attempts of one outbox item the cloud rejected; absent until the first rejection.</summary>
public sealed class SyncDeliveryRecord
{
    public Guid OutboxId { get; set; }

    public int Attempts { get; set; }

    public string? LastError { get; set; }

    /// <summary>Not retried before this time.</summary>
    public DateTimeOffset NextAttemptAtUtc { get; set; }
}
