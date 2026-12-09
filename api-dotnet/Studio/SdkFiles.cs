using System.Reflection;

namespace CombatTelemetry.Studio;

/// <summary>Serves the Luau SDK and the Studio plugin (embedded at build time, or read from the repo in development).</summary>
public sealed class SdkFiles(IHostEnvironment env)
{
    public const string SdkFileName = "CombatTelemetry.lua";
    public const string PluginFileName = "CombatTelemetryBridge.plugin.lua";

    private static readonly Dictionary<string, string> RepoPaths = new(StringComparer.Ordinal)
    {
        [SdkFileName] = Path.Combine("..", "sdk-luau", SdkFileName),
        [PluginFileName] = Path.Combine("..", "studio-plugin", PluginFileName),
    };

    public string? Read(string fileName)
    {
        if (!RepoPaths.TryGetValue(fileName, out var repoPath))
        {
            return null;
        }

        // In development prefer the working copy so edits show up without rebuilding.
        if (env.IsDevelopment())
        {
            var path = Path.GetFullPath(Path.Combine(env.ContentRootPath, repoPath));
            if (File.Exists(path))
            {
                return File.ReadAllText(path);
            }
        }

        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("sdk/" + fileName);
        if (stream is null)
        {
            return null;
        }

        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}

public sealed record PluginInstallResult(bool Ok, string? Path, string? Error);

public sealed class PluginInstaller(SdkFiles files)
{
    public static string? PluginsFolder()
    {
        if (OperatingSystem.IsWindows())
        {
            return System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Roblox", "Plugins");
        }

        if (OperatingSystem.IsMacOS())
        {
            return System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Documents", "Roblox", "Plugins");
        }

        return null;
    }

    public static string? InstalledPath()
    {
        var folder = PluginsFolder();
        if (folder is null)
        {
            return null;
        }

        var path = System.IO.Path.Combine(folder, "CombatTelemetryBridge.lua");
        return File.Exists(path) ? path : null;
    }

    public PluginInstallResult Install()
    {
        var source = files.Read(SdkFiles.PluginFileName);
        if (source is null)
        {
            return new PluginInstallResult(false, null, "The plugin file is not bundled with this build.");
        }

        var folder = PluginsFolder();
        if (folder is null)
        {
            return new PluginInstallResult(false, null,
                "Roblox Studio only runs on Windows and macOS. Download the plugin file and copy it into Studio's Plugins folder on that machine.");
        }

        try
        {
            Directory.CreateDirectory(folder);
            var path = System.IO.Path.Combine(folder, "CombatTelemetryBridge.lua");
            File.WriteAllText(path, source);
            return new PluginInstallResult(true, path, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new PluginInstallResult(false, null, "Could not write the plugin: " + ex.Message);
        }
    }
}
