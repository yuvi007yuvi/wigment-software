using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace MRF.Weighment.CloudSync;

/// <summary>Creates this PC's own cloud login, so nobody has to make one by hand.</summary>
public interface ICloudAccountProvisioner
{
    Task<CloudSettings> CreateAccountAsync(ActivationCode code, CancellationToken cancellationToken);
}

/// <summary>
/// Signs the PC up at Supabase Auth with a generated email and a random password. The account has
/// no rights until the registration code is used (w360_enroll writes its claims), so open sign-up
/// is harmless. The project must have "Confirm email" turned off (Authentication, Sign In / Providers, Email).
/// </summary>
public sealed class SupabaseAccountProvisioner : ICloudAccountProvisioner
{
    private readonly HttpClient _http;

    public SupabaseAccountProvisioner(HttpClient http)
    {
        _http = http;
    }

    public async Task<CloudSettings> CreateAccountAsync(ActivationCode code, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(code);
        var email = MakeEmail(code.BaseEmail);
        var password = MakePassword();

        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(code.ProjectUrl, "auth/v1/signup"))
        {
            Content = JsonContent.Create(new { email, password }),
        };
        request.Headers.Add("apikey", code.AnonKey);
        using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            throw new CloudAuthorizationException("The cloud would not create an account for this PC: " + Message(body));
        }

        // With "Confirm email" on, Supabase answers success but returns no session.
        JsonNode? node = null;
        try
        {
            node = JsonNode.Parse(body);
        }
        catch (JsonException)
        {
        }

        if (node?["access_token"] is null)
        {
            throw new CloudAuthorizationException(
                "The cloud created the account but is waiting for email confirmation. In Supabase turn off Authentication, Sign In / Providers, Email, \"Confirm email\", then try again.");
        }

        var settings = new CloudSettings(code.ProjectUrl, code.AnonKey, email, password);
        settings.EnsureValid();
        return settings;
    }

    /// <summary>
    /// "name@gmail.com" becomes "name+pc1a2b3c4d@gmail.com": a real, valid domain (so the cloud accepts it)
    /// that stays unique per PC. Without a base email a placeholder domain is used.
    /// </summary>
    internal static string MakeEmail(string? baseEmail)
    {
        var tag = "pc" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(5));
        var at = baseEmail?.LastIndexOf('@') ?? -1;
        if (baseEmail is null || at <= 0 || at == baseEmail.Length - 1)
        {
            return tag + "@w360-pc.example.com";
        }

        var local = baseEmail[..at];
        var plus = local.IndexOf('+', StringComparison.Ordinal);
        if (plus > 0)
        {
            local = local[..plus];
        }

        return $"{local}+{tag}{baseEmail[at..]}";
    }

    internal static string MakePassword() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(24)).Replace('+', 'A').Replace('/', 'B').TrimEnd('=') + "9z";

    private static string Message(string body)
    {
        try
        {
            var node = JsonNode.Parse(body);
            foreach (var key in new[] { "msg", "message", "error_description", "error" })
            {
                if (node?[key]?.GetValue<string>() is { Length: > 0 } text)
                {
                    return text.Length <= 200 ? text : text[..200];
                }
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
        }

        return "unexpected answer.";
    }
}
