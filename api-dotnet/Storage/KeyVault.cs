using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;

namespace CombatTelemetry.Storage;

/// <summary>
/// Stores the Roblox Open Cloud API key. Windows: encrypted with DPAPI (current user).
/// macOS/Linux: a file readable only by the current user (0600).
/// </summary>
public sealed class KeyVault(SettingsStore settings, Func<string> dataDir)
{
    private static readonly byte[] Entropy = "combat-telemetry/open-cloud-key/v1"u8.ToArray();

    public KeyVault(SettingsStore settings, string dataDir) : this(settings, () => dataDir)
    {
    }

    private string KeyFile => Path.Combine(dataDir(), "apikey");

    public bool HasKey => Get() is not null;

    public string? Get()
    {
        var stored = settings.Get("api_key");
        if (stored is null)
        {
            return null;
        }

        try
        {
            if (stored.StartsWith("dpapi:", StringComparison.Ordinal) && OperatingSystem.IsWindows())
            {
                return Unprotect(stored["dpapi:".Length..]);
            }

            if (stored == "file" && File.Exists(KeyFile))
            {
                var text = File.ReadAllText(KeyFile).Trim();
                return text.Length > 0 ? text : null;
            }
        }
        catch (CryptographicException)
        {
            return null;
        }
        catch (IOException)
        {
            return null;
        }

        return null;
    }

    public void Set(string? apiKey)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            settings.Set("api_key", null);
            if (File.Exists(KeyFile))
            {
                File.Delete(KeyFile);
            }

            return;
        }

        apiKey = apiKey.Trim();
        if (OperatingSystem.IsWindows())
        {
            settings.Set("api_key", "dpapi:" + Protect(apiKey));
            return;
        }

        Directory.CreateDirectory(dataDir());
        File.WriteAllText(KeyFile, string.Empty);
        File.SetUnixFileMode(KeyFile, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        File.WriteAllText(KeyFile, apiKey);
        settings.Set("api_key", "file");
    }

    [SupportedOSPlatform("windows")]
    private static string Protect(string value) =>
        Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(value), Entropy, DataProtectionScope.CurrentUser));

    [SupportedOSPlatform("windows")]
    private static string Unprotect(string value) =>
        Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(value), Entropy, DataProtectionScope.CurrentUser));
}
