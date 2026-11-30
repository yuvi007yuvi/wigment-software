using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using MRF.Weighment.CloudSync;

namespace MRF.Weighment.Tests.CloudSync;

/// <summary>Activation codes and automatic creation of the PC's cloud login, against a stubbed Supabase.</summary>
public class ActivationTests
{
    private static readonly ActivationCode Sample = new(new Uri("https://abcd.supabase.co"), "sb_publishable_abc", "ABCD-1234-EF56", "admin@example.org");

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

    [Fact]
    public void A_code_survives_copy_and_paste_with_line_breaks_and_spaces()
    {
        var text = Sample.Format();
        var pasted = string.Join("\r\n ", Enumerable.Range(0, (text.Length / 40) + 1).Select(i => text.Substring(i * 40, Math.Min(40, text.Length - (i * 40)))));

        Assert.True(ActivationCode.TryParse(pasted, out var code, out var error), error);
        Assert.Equal(Sample, code);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("hello")]
    [InlineData("W360.not-base64!!")]
    [InlineData("W360.e30")] // {} has none of the fields
    public void Bad_codes_give_a_message_instead_of_throwing(string? text)
    {
        Assert.False(ActivationCode.TryParse(text, out var code, out var error));
        Assert.Null(code);
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact]
    public void A_code_carrying_a_secret_key_or_plain_http_is_refused()
    {
        var secret = Sample with { AnonKey = "sb_secret_xyz" };
        Assert.False(ActivationCode.TryParse(secret.Format(), out _, out var error));
        Assert.Contains("secret", error, StringComparison.OrdinalIgnoreCase);

        var http = Convert.ToBase64String(Encoding.UTF8.GetBytes("""{"v":1,"u":"http://abcd.supabase.co","k":"k","c":"c"}""")).TrimEnd('=');
        Assert.False(ActivationCode.TryParse("W360." + http, out _, out _));
    }

    [Fact]
    public void Generated_login_uses_a_plus_address_of_the_admin_email_and_a_strong_random_password()
    {
        var a = SupabaseAccountProvisioner.MakeEmail("admin@example.org");
        var b = SupabaseAccountProvisioner.MakeEmail("admin+old@example.org");
        Assert.Matches("^admin\\+pc[0-9a-f]{10}@example\\.org$", a);
        Assert.Matches("^admin\\+pc[0-9a-f]{10}@example\\.org$", b);
        Assert.NotEqual(a, SupabaseAccountProvisioner.MakeEmail("admin@example.org"));
        Assert.EndsWith("@w360-pc.example.com", SupabaseAccountProvisioner.MakeEmail(null), StringComparison.Ordinal);
        Assert.True(SupabaseAccountProvisioner.MakePassword().Length >= 30);
    }

    [Fact]
    public async Task Sign_up_returns_settings_for_the_new_login()
    {
        var handler = new StubHandler((req, _) => req.RequestUri!.AbsolutePath == "/auth/v1/signup"
            ? Json("""{"access_token":"t","refresh_token":"r","expires_in":3600}""")
            : new HttpResponseMessage(HttpStatusCode.NotFound));

        var settings = await new SupabaseAccountProvisioner(new HttpClient(handler)).CreateAccountAsync(Sample, CancellationToken.None);

        var (request, body) = Assert.Single(handler.Calls);
        Assert.Equal("sb_publishable_abc", request.Headers.GetValues("apikey").Single());
        var sent = JsonNode.Parse(body)!;
        Assert.Equal(settings.Email, (string?)sent["email"]);
        Assert.Equal(settings.Password, (string?)sent["password"]);
        Assert.Equal(Sample.ProjectUrl, settings.ProjectUrl);
    }

    [Fact]
    public async Task Email_confirmation_and_refused_sign_ups_are_explained()
    {
        var confirm = new StubHandler((_, _) => Json("""{"id":"u1","email":"x"}""")); // success without a session
        var ex1 = await Assert.ThrowsAsync<CloudAuthorizationException>(() => new SupabaseAccountProvisioner(new HttpClient(confirm)).CreateAccountAsync(Sample, CancellationToken.None));
        Assert.Contains("Confirm email", ex1.Message, StringComparison.Ordinal);

        var closed = new StubHandler((_, _) => Json("""{"msg":"Signups not allowed for this instance"}""", HttpStatusCode.UnprocessableEntity));
        var ex2 = await Assert.ThrowsAsync<CloudAuthorizationException>(() => new SupabaseAccountProvisioner(new HttpClient(closed)).CreateAccountAsync(Sample, CancellationToken.None));
        Assert.Contains("Signups not allowed", ex2.Message, StringComparison.Ordinal);
    }
}
