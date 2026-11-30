using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.Json;

namespace MRF.Weighment.CloudSync;

/// <summary>
/// One code that holds everything a PC needs to join the cloud: the project URL, the public
/// anon/publishable key, the one-time registration code, and the base email the PC derives its
/// own account name from. The Super Admin copies it from the web console; the PC owner pastes it
/// once. It contains no secret: the anon key is public by design, and the registration code works
/// once and expires.
/// </summary>
public sealed record ActivationCode(Uri ProjectUrl, string AnonKey, string RegistrationCode, string? BaseEmail)
{
    public const string Prefix = "W360.";

    public string Format()
    {
        var json = JsonSerializer.Serialize(new { v = 1, u = ProjectUrl.ToString(), k = AnonKey, c = RegistrationCode, m = BaseEmail });
        return Prefix + Convert.ToBase64String(Encoding.UTF8.GetBytes(json)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    /// <summary>Reads a code pasted by a person (whitespace and line breaks are ignored).</summary>
    public static bool TryParse(string? text, [NotNullWhen(true)] out ActivationCode? code, [NotNullWhen(false)] out string? error)
    {
        code = null;
        var clean = string.Concat((text ?? string.Empty).Where(c => !char.IsWhiteSpace(c)));
        if (!clean.StartsWith(Prefix, StringComparison.Ordinal))
        {
            error = "This is not an activation code. It starts with W360. and comes from the Super Admin web console.";
            return false;
        }

        try
        {
            var b64 = clean[Prefix.Length..].Replace('-', '+').Replace('_', '/');
            b64 = b64.PadRight(b64.Length + ((4 - (b64.Length % 4)) % 4), '=');
            using var doc = JsonDocument.Parse(Convert.FromBase64String(b64));
            var root = doc.RootElement;
            if (root.GetProperty("v").GetInt32() != 1)
            {
                error = "This activation code is from a newer version. Update the app first.";
                return false;
            }

            var url = root.GetProperty("u").GetString();
            var key = root.GetProperty("k").GetString();
            var registration = root.GetProperty("c").GetString();
            var email = root.TryGetProperty("m", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps
                || string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(registration))
            {
                error = "The activation code is incomplete. Ask the Super Admin for a new one.";
                return false;
            }

            if (CloudSettings.LooksLikeServiceRoleKey(key))
            {
                error = "This code carries a secret (service_role) key. Do not use it; ask for a new code from the web console.";
                return false;
            }

            code = new ActivationCode(uri, key.Trim(), registration.Trim(), string.IsNullOrWhiteSpace(email) ? null : email.Trim());
            error = null;
            return true;
        }
        catch (Exception ex) when (ex is FormatException or JsonException or KeyNotFoundException or InvalidOperationException)
        {
            error = "The activation code is damaged. Copy it again completely, or ask for a new one.";
            return false;
        }
    }
}
