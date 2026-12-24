using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace MRF.Weighment.CloudSync;

/// <summary>
/// Connection details for this installation's cloud account. The key is the project's
/// public anon/publishable key; the service_role key must never be used here.
/// </summary>
public sealed record CloudSettings(Uri ProjectUrl, string AnonKey, string Email, string Password)
{
    public void EnsureValid()
    {
        if (ProjectUrl.Scheme != Uri.UriSchemeHttps)
        {
            throw new ArgumentException("The Supabase project URL must use https.");
        }

        if (string.IsNullOrWhiteSpace(AnonKey) || string.IsNullOrWhiteSpace(Email) || string.IsNullOrWhiteSpace(Password))
        {
            throw new ArgumentException("Project URL, anon key, email and password are all required.");
        }

        if (LooksLikeServiceRoleKey(AnonKey))
        {
            throw new ArgumentException("This is a service_role (secret) key. Use the project's anon / publishable key - the service_role key must never be stored on a desktop PC.");
        }
    }

    /// <summary>Detects service-role keys: legacy JWT keys carry "role":"service_role"; new secret keys start with "sb_secret_".</summary>
    public static bool LooksLikeServiceRoleKey(string key)
    {
        if (key.StartsWith("sb_secret_", StringComparison.Ordinal))
        {
            return true;
        }

        var parts = key.Split('.');
        if (parts.Length != 3)
        {
            return false;
        }

        try
        {
            var payload = parts[1].Replace('-', '+').Replace('_', '/');
            payload = payload.PadRight(payload.Length + ((4 - (payload.Length % 4)) % 4), '=');
            var json = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(payload));
            return json.Contains("\"service_role\"", StringComparison.Ordinal);
        }
        catch (FormatException)
        {
            return false;
        }
    }
}

/// <summary>One record to upload (matches the w360_sync_upsert item shape).</summary>
public sealed record SyncDocument(
    [property: JsonPropertyName("client_id")] Guid ClientId,
    [property: JsonPropertyName("entity_type")] string EntityType,
    [property: JsonPropertyName("entity_id")] Guid EntityId,
    [property: JsonPropertyName("revision")] int Revision,
    [property: JsonPropertyName("site_id")] Guid? SiteId,
    [property: JsonPropertyName("payload")] JsonNode Payload,
    [property: JsonPropertyName("payload_hash")] string PayloadHash);

public enum SyncItemStatus
{
    Applied,
    Duplicate,
    Conflict,
    Rejected,
}

public sealed record SyncItemResult(string EntityType, Guid EntityId, int Revision, SyncItemStatus Status, string? Detail);

public sealed record PulledConfiguration(int Revision, string Json);

/// <summary>The licence the Super Admin set in the cloud. Any field may be absent.</summary>
public sealed record PulledLicense(string? Status, DateOnly? ValidUntil, int? MaxInstallations);

/// <summary>A user administration request queued for this PC by the Super Admin.</summary>
public sealed record CloudCommand(Guid Id, string Kind, JsonNode Payload);

/// <summary>The outcome of one request, sent back to the cloud.</summary>
public sealed record CommandAck(Guid Id, bool Succeeded, string Detail);

/// <summary>Cloud API used by the sync engine (Supabase in production, a fake in tests).</summary>
public interface ICloudSyncClient
{
    Task<IReadOnlyList<SyncItemResult>> UpsertAsync(IReadOnlyList<SyncDocument> documents, CancellationToken cancellationToken);

    Task<PulledConfiguration?> PullConfigurationAsync(int knownRevision, CancellationToken cancellationToken);

    /// <summary>The company licence as held in the cloud; null when the cloud has none.</summary>
    Task<PulledLicense?> PullLicenseAsync(CancellationToken cancellationToken);

    Task HeartbeatAsync(int pendingCount, string appVersion, CancellationToken cancellationToken);

    /// <summary>Pending Super Admin requests for this installation.</summary>
    Task<IReadOnlyList<CloudCommand>> PullCommandsAsync(CancellationToken cancellationToken);

    /// <summary>Reports requests as done or failed in one call; the cloud then discards any password they carried.</summary>
    Task AckCommandsAsync(IReadOnlyList<CommandAck> results, CancellationToken cancellationToken);

    /// <summary>Removes the cloud copies of the slips a sheet import request replaced on this PC.</summary>
    Task PurgeReplacedSlipsAsync(Guid commandId, IReadOnlyList<Guid> weighmentIds, CancellationToken cancellationToken);

    /// <summary>
    /// Registers this installation's ids on its cloud account with a one-time code from the Super Admin.
    /// Later calls carry the new claims.
    /// </summary>
    Task EnrollAsync(Enrollment enrollment, CancellationToken cancellationToken);
}

/// <summary>A one-time registration code plus the local ids it registers.</summary>
public sealed record Enrollment(string Code, Guid ClientId, Guid SiteId, Guid InstallationId);

/// <summary>The cloud refused the request for a reason retrying will not fix (bad credentials, not registered, …).</summary>
public sealed class CloudAuthorizationException : Exception
{
    public CloudAuthorizationException(string message)
        : base(message)
    {
    }

    public CloudAuthorizationException()
    {
    }

    public CloudAuthorizationException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
