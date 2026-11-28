using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using MRF.Weighment.CloudSync;

namespace MRF.Weighment.Tests.CloudSync;

/// <summary>The HTTP client against a stubbed Supabase (no network). Real Supabase behaviour is not tested here.</summary>
public class SupabaseSyncClientTests
{
    private static readonly CloudSettings Settings = new(new Uri("https://example.supabase.co"), "anon-key", "pc1@example.com", "secret-pw");

    private sealed class StubHandler(Func<HttpRequestMessage, string, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<(HttpRequestMessage Request, string Body)> Calls { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
            Calls.Add((request, body));
            return respond(request, body);
        }
    }

    private static HttpResponseMessage Json(string json, HttpStatusCode code = HttpStatusCode.OK) =>
        new(code) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Token(string access) =>
        Json($$"""{"access_token":"{{access}}","refresh_token":"r-{{access}}","expires_in":3600}""");

    [Fact]
    public async Task Signs_in_then_calls_rpc_with_bearer_token_and_parses_results()
    {
        var handler = new StubHandler((req, _) => req.RequestUri!.AbsolutePath switch
        {
            "/auth/v1/token" => Token("t1"),
            "/rest/v1/rpc/w360_sync_upsert" => Json("""[{"entity_type":"site","entity_id":"0195f7c2-0000-7000-8000-000000000001","revision":2,"status":"conflict","detail":"cloud newer"}]"""),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });
        using var client = new SupabaseSyncClient(new HttpClient(handler), Settings, TimeProvider.System);

        var doc = new SyncDocument(Guid.NewGuid(), "site", new Guid("0195f7c2-0000-7000-8000-000000000001"), 2, null, JsonNode.Parse("""{"a":1}""")!, "h");
        var results = await client.UpsertAsync([doc], CancellationToken.None);

        var result = Assert.Single(results);
        Assert.Equal(SyncItemStatus.Conflict, result.Status);
        Assert.Equal("cloud newer", result.Detail);

        var (signIn, signInBody) = handler.Calls[0];
        Assert.Equal("grant_type=password", signIn.RequestUri!.Query.TrimStart('?'));
        Assert.Equal("anon-key", signIn.Headers.GetValues("apikey").Single());
        Assert.Contains("pc1@example.com", signInBody, StringComparison.Ordinal);

        var (rpc, rpcBody) = handler.Calls[1];
        Assert.Equal("Bearer t1", rpc.Headers.Authorization!.ToString());
        Assert.Contains("\"p_items\"", rpcBody, StringComparison.Ordinal);
        Assert.Contains("\"entity_type\":\"site\"", rpcBody, StringComparison.Ordinal);
        Assert.Contains("\"payload_hash\":\"h\"", rpcBody, StringComparison.Ordinal);

        // Token is reused for the next call.
        await client.UpsertAsync([doc], CancellationToken.None);
        Assert.Single(handler.Calls, c => c.Request.RequestUri!.AbsolutePath == "/auth/v1/token");
    }

    [Fact]
    public async Task Expired_token_is_refreshed_once_on_401()
    {
        var rpcCalls = 0;
        var handler = new StubHandler((req, body) =>
        {
            if (req.RequestUri!.AbsolutePath == "/auth/v1/token")
            {
                return body.Contains("refresh_token", StringComparison.Ordinal) ? Token("t2") : Token("t1");
            }

            rpcCalls++;
            return req.Headers.Authorization!.Parameter == "t1" ? new HttpResponseMessage(HttpStatusCode.Unauthorized) : Json("null");
        });
        using var client = new SupabaseSyncClient(new HttpClient(handler), Settings, TimeProvider.System);

        await client.HeartbeatAsync(0, "1.0", CancellationToken.None);

        Assert.Equal(2, rpcCalls);
        Assert.Contains(handler.Calls, c => c.Request.RequestUri!.Query.Contains("refresh_token", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Enroll_sends_code_and_ids_then_refreshes_the_token_for_the_new_claims()
    {
        var tokens = 0;
        var handler = new StubHandler((req, body) =>
        {
            if (req.RequestUri!.AbsolutePath == "/auth/v1/token")
            {
                tokens++;
                return Token("t" + tokens);
            }

            return Json("\"registered\"");
        });
        using var client = new SupabaseSyncClient(new HttpClient(handler), Settings, TimeProvider.System);
        var ids = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());

        await client.EnrollAsync(new Enrollment(" abcd-1234-ef56 ", ids.Item1, ids.Item2, ids.Item3), CancellationToken.None);
        await client.HeartbeatAsync(0, "1.0", CancellationToken.None);

        var enroll = handler.Calls.Single(c => c.Request.RequestUri!.AbsolutePath == "/rest/v1/rpc/w360_enroll");
        Assert.Contains("\"p_code\":\"abcd-1234-ef56\"", enroll.Body, StringComparison.Ordinal);
        Assert.Contains(ids.Item3.ToString(), enroll.Body, StringComparison.Ordinal);
        Assert.Equal("Bearer t1", enroll.Request.Headers.Authorization!.ToString());

        var heartbeat = handler.Calls.Single(c => c.Request.RequestUri!.AbsolutePath == "/rest/v1/rpc/w360_heartbeat");
        Assert.Equal("Bearer t2", heartbeat.Request.Headers.Authorization!.ToString());
        Assert.Contains(handler.Calls, c => c.Request.RequestUri!.Query.Contains("refresh_token", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Wrong_password_is_an_authorisation_error()
    {
        var handler = new StubHandler((_, _) => Json("""{"error":"invalid_grant"}""", HttpStatusCode.BadRequest));
        using var client = new SupabaseSyncClient(new HttpClient(handler), Settings, TimeProvider.System);

        await Assert.ThrowsAsync<CloudAuthorizationException>(() => client.HeartbeatAsync(0, "1.0", CancellationToken.None));
    }

    [Fact]
    public async Task Server_error_is_a_network_failure_not_an_authorisation_error()
    {
        var handler = new StubHandler((req, _) => req.RequestUri!.AbsolutePath == "/auth/v1/token" ? Token("t1") : Json("{}", HttpStatusCode.BadGateway));
        using var client = new SupabaseSyncClient(new HttpClient(handler), Settings, TimeProvider.System);

        await Assert.ThrowsAsync<HttpRequestException>(() => client.HeartbeatAsync(0, "1.0", CancellationToken.None));
    }

    [Theory]
    [InlineData("sb_secret_abc123")]
    [InlineData("eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.eyJyb2xlIjoic2VydmljZV9yb2xlIn0.sig")] // {"role":"service_role"}
    public void Service_role_keys_are_refused(string key)
    {
        var ex = Assert.Throws<ArgumentException>(() => (Settings with { AnonKey = key }).EnsureValid());
        Assert.Contains("service_role", ex.Message, StringComparison.Ordinal);
        Assert.Throws<ArgumentException>(() => new SupabaseSyncClient(new HttpClient(), Settings with { AnonKey = key }, TimeProvider.System));
    }

    [Theory]
    [InlineData("sb_publishable_abc123")]
    [InlineData("eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.eyJyb2xlIjoiYW5vbiJ9.sig")] // {"role":"anon"}
    public void Anon_keys_are_accepted(string key) => (Settings with { AnonKey = key }).EnsureValid();

    [Fact]
    public void Plain_http_is_refused() =>
        Assert.Throws<ArgumentException>(() => (Settings with { ProjectUrl = new Uri("http://example.supabase.co") }).EnsureValid());

    [Fact]
    public void Dpapi_store_round_trips_and_unreadable_file_counts_as_not_configured()
    {
        var path = Path.Combine(Path.GetTempPath(), "mrf-cred-" + Guid.NewGuid().ToString("N"), "cloud.credentials");
        try
        {
            var store = new DpapiCredentialStore(path);
            Assert.Null(store.Load());
            store.Save(Settings);
            Assert.Equal(Settings, store.Load());
            Assert.DoesNotContain("secret-pw", File.ReadAllText(path), StringComparison.Ordinal);

            File.WriteAllBytes(path, [1, 2, 3]);
            Assert.Null(store.Load());

            store.Clear();
            Assert.False(File.Exists(path));
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(path)!, recursive: true);
        }
    }
}
