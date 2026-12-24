using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace MRF.Weighment.CloudSync;

/// <summary>
/// Talks to Supabase over HTTPS: signs in the installation's own account (password grant,
/// then refresh tokens) and calls the w360_* RPC functions. Tenant isolation is enforced in
/// the database from the token's app_metadata, not by anything this client sends.
/// </summary>
public sealed class SupabaseSyncClient : ICloudSyncClient, IDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly HttpClient _http;
    private readonly CloudSettings _settings;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private string? _accessToken;
    private string? _refreshToken;
    private DateTimeOffset _expiresAt;

    public SupabaseSyncClient(HttpClient http, CloudSettings settings, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(settings);
        settings.EnsureValid();
        _http = http;
        _settings = settings;
        _time = time;
    }

    public async Task<IReadOnlyList<SyncItemResult>> UpsertAsync(IReadOnlyList<SyncDocument> documents, CancellationToken cancellationToken)
    {
        var rows = await RpcAsync<List<UpsertRow>>("w360_sync_upsert", new { p_items = documents }, cancellationToken).ConfigureAwait(false);
        return rows.Select(r => new SyncItemResult(r.EntityType, r.EntityId, r.Revision, ParseStatus(r.Status), r.Detail)).ToList();
    }

    public async Task<PulledConfiguration?> PullConfigurationAsync(int knownRevision, CancellationToken cancellationToken)
    {
        var rows = await RpcAsync<List<ConfigRow>>("w360_pull_configuration", new { p_known_revision = knownRevision }, cancellationToken).ConfigureAwait(false);
        return rows.Count == 0 ? null : new PulledConfiguration(rows[0].Revision, rows[0].Payload.ToJsonString());
    }

    public async Task<PulledLicense?> PullLicenseAsync(CancellationToken cancellationToken)
    {
        var node = await RpcAsync<JsonNode?>("w360_pull_license", new { }, cancellationToken).ConfigureAwait(false);
        if (node is not JsonObject license)
        {
            return null;
        }

        DateOnly? validUntil = null;
        if (license["validUntil"]?.GetValue<string>() is { Length: >= 10 } text
            && DateOnly.TryParseExact(text[..10], "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var date))
        {
            validUntil = date;
        }

        var max = (license["maxInstallations"] ?? license["maxPcs"]) is { } m && int.TryParse(m.ToString(), System.Globalization.CultureInfo.InvariantCulture, out var n) ? n : (int?)null;
        return new PulledLicense(license["status"]?.ToString(), validUntil, max);
    }

    public Task HeartbeatAsync(int pendingCount, string appVersion, CancellationToken cancellationToken) =>
        RpcAsync<JsonNode>("w360_heartbeat", new { p_pending_count = pendingCount, p_app_version = appVersion }, cancellationToken);

    public async Task<IReadOnlyList<CloudCommand>> PullCommandsAsync(CancellationToken cancellationToken)
    {
        var rows = await RpcAsync<List<CommandRow>>("w360_pull_commands", new { }, cancellationToken).ConfigureAwait(false);
        return rows.Select(r => new CloudCommand(r.Id, r.Kind, r.Payload)).ToList();
    }

    public Task AckCommandsAsync(IReadOnlyList<CommandAck> results, CancellationToken cancellationToken) =>
        RpcAsync<JsonNode>("w360_ack_commands", new { p_results = results.Select(r => new { id = r.Id, ok = r.Succeeded, detail = r.Detail }).ToList() }, cancellationToken);

    public Task PurgeReplacedSlipsAsync(Guid commandId, IReadOnlyList<Guid> weighmentIds, CancellationToken cancellationToken) =>
        RpcAsync<JsonNode>("w360_purge_replaced_slips", new { p_command_id = commandId, p_ids = weighmentIds }, cancellationToken);

    public async Task EnrollAsync(Enrollment enrollment, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(enrollment);
        await RpcAsync<JsonNode>(
            "w360_enroll",
            new { p_code = enrollment.Code.Trim(), p_client_id = enrollment.ClientId, p_site_id = enrollment.SiteId, p_installation_id = enrollment.InstallationId },
            cancellationToken).ConfigureAwait(false);

        // The ids are now in app_metadata; the next call refreshes the token to carry them.
        _accessToken = null;
    }

    public void Dispose() => _tokenLock.Dispose();

    private async Task<T> RpcAsync<T>(string function, object body, CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            var token = await GetAccessTokenAsync(forceNew: attempt > 0, cancellationToken).ConfigureAwait(false);
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(_settings.ProjectUrl, $"rest/v1/rpc/{function}"))
            {
                Content = JsonContent.Create(body, options: Json),
            };
            request.Headers.Add("apikey", _settings.AnonKey);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

            using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.Unauthorized && attempt == 0)
            {
                continue; // token expired or revoked: get a new one once
            }

            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                var detail = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                throw new CloudAuthorizationException($"The cloud refused this installation ({(int)response.StatusCode}). Check that it is registered (app_metadata) and the schema is installed. {Trim(detail)}");
            }

            if (!response.IsSuccessStatusCode)
            {
                var detail = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                throw new HttpRequestException($"Cloud call {function} failed: {(int)response.StatusCode} {Trim(detail)}", null, response.StatusCode);
            }

            return (await response.Content.ReadFromJsonAsync<T>(Json, cancellationToken).ConfigureAwait(false))!;
        }
    }

    private async Task<string> GetAccessTokenAsync(bool forceNew, CancellationToken cancellationToken)
    {
        await _tokenLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!forceNew && _accessToken is not null && _time.GetUtcNow() < _expiresAt - TimeSpan.FromMinutes(1))
            {
                return _accessToken;
            }

            if (_refreshToken is not null)
            {
                var refreshed = await TokenAsync("refresh_token", new { refresh_token = _refreshToken }, cancellationToken).ConfigureAwait(false);
                if (refreshed is not null)
                {
                    return Store(refreshed);
                }
            }

            var signedIn = await TokenAsync("password", new { email = _settings.Email, password = _settings.Password }, cancellationToken).ConfigureAwait(false)
                ?? throw new CloudAuthorizationException("Cloud sign-in failed: check the installation email and password.");
            return Store(signedIn);
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    private async Task<TokenResponse?> TokenAsync(string grant, object body, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(_settings.ProjectUrl, $"auth/v1/token?grant_type={grant}"))
        {
            Content = JsonContent.Create(body, options: Json),
        };
        request.Headers.Add("apikey", _settings.AnonKey);
        using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized)
        {
            return null; // wrong credentials / refresh token no longer valid
        }

        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<TokenResponse>(Json, cancellationToken).ConfigureAwait(false);
    }

    private string Store(TokenResponse token)
    {
        _accessToken = token.AccessToken;
        _refreshToken = token.RefreshToken;
        _expiresAt = _time.GetUtcNow().AddSeconds(Math.Max(60, token.ExpiresIn));
        return _accessToken;
    }

    private static SyncItemStatus ParseStatus(string status) => status switch
    {
        "applied" => SyncItemStatus.Applied,
        "duplicate" => SyncItemStatus.Duplicate,
        "conflict" => SyncItemStatus.Conflict,
        _ => SyncItemStatus.Rejected,
    };

    private static string Trim(string text) => text.Length <= 300 ? text : text[..300];

    private sealed record TokenResponse(
        [property: JsonPropertyName("access_token")] string AccessToken,
        [property: JsonPropertyName("refresh_token")] string RefreshToken,
        [property: JsonPropertyName("expires_in")] int ExpiresIn);

    private sealed record UpsertRow(
        [property: JsonPropertyName("entity_type")] string EntityType,
        [property: JsonPropertyName("entity_id")] Guid EntityId,
        [property: JsonPropertyName("revision")] int Revision,
        [property: JsonPropertyName("status")] string Status,
        [property: JsonPropertyName("detail")] string? Detail);

    private sealed record CommandRow(
        [property: JsonPropertyName("id")] Guid Id,
        [property: JsonPropertyName("kind")] string Kind,
        [property: JsonPropertyName("payload")] JsonNode Payload);

    private sealed record ConfigRow(
        [property: JsonPropertyName("revision")] int Revision,
        [property: JsonPropertyName("payload")] JsonNode Payload);
}
