using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace MRF.Weighment.CloudSync;

/// <summary>Where this installation's cloud credentials are kept.</summary>
public interface ICloudCredentialStore
{
    CloudSettings? Load();

    void Save(CloudSettings settings);

    void Clear();
}

/// <summary>
/// Stores the cloud settings encrypted with Windows DPAPI (machine scope, so the background
/// sync works for whichever Windows user runs the app on the cabin PC). The file is useless on
/// another machine. Restricting the data folder to the app's users is done by the installer.
/// </summary>
public sealed class DpapiCredentialStore : ICloudCredentialStore
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("MRF.Weighment.CloudSync.v1");

    private readonly string _path;

    public DpapiCredentialStore(string path)
    {
        _path = path;
    }

    public CloudSettings? Load()
    {
        if (!File.Exists(_path) || !OperatingSystem.IsWindows())
        {
            return null;
        }

        try
        {
            var json = ProtectedData.Unprotect(File.ReadAllBytes(_path), Entropy, DataProtectionScope.LocalMachine);
            var stored = JsonSerializer.Deserialize<Stored>(json);
            return stored is null ? null : new CloudSettings(new Uri(stored.Url), stored.Key, stored.Email, stored.Password);
        }
        catch (CryptographicException)
        {
            return null; // copied from another PC or corrupted: treat as not configured
        }
    }

    public void Save(CloudSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        settings.EnsureValid();
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("Encrypted credential storage requires Windows.");
        }

        var json = JsonSerializer.SerializeToUtf8Bytes(new Stored(settings.ProjectUrl.ToString(), settings.AnonKey, settings.Email, settings.Password));
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        File.WriteAllBytes(_path, ProtectedData.Protect(json, Entropy, DataProtectionScope.LocalMachine));
    }

    public void Clear()
    {
        if (File.Exists(_path))
        {
            File.Delete(_path);
        }
    }

    private sealed record Stored(string Url, string Key, string Email, string Password);
}
