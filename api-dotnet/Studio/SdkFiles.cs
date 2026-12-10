using System.Reflection;

namespace CombatTelemetry.Studio;

/// <summary>Serves the Luau SDK and the Studio plugin (embedded at build time, or read from the repo in development).</summary>
public sealed class SdkFiles(IHostEnvironment env)
{
    public const string SdkFileName = "CombatTelemetry.lua";
    public const string SdkModelFileName = "CombatTelemetry.rbxmx";
    public const string PluginFileName = "CombatTelemetryBridge.plugin.lua";

    private static readonly Dictionary<string, string> RepoPaths = new(StringComparer.Ordinal)
    {
        [SdkFileName] = Path.Combine("..", "sdk-luau", SdkFileName),
        [PluginFileName] = Path.Combine("..", "studio-plugin", PluginFileName),
    };

    public string? Read(string fileName)
    {
        if (string.Equals(fileName, SdkModelFileName, StringComparison.Ordinal))
        {
            var source = Read(SdkFileName);
            return source is null ? null : BuildModuleRbxmx("CombatTelemetry", source);
        }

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

    /// <summary>Wraps Luau source in a valid Roblox Studio XML model (.rbxmx) containing one ModuleScript.</summary>
    public static string BuildModuleRbxmx(string moduleName, string luauSource)
    {
        var escapedSource = luauSource.Replace("]]>", "]]]]><![CDATA[>", StringComparison.Ordinal);
        var escapedName = System.Security.SecurityElement.Escape(moduleName) ?? moduleName;
        return string.Join('\n',
            "<roblox xmlns:xmime=\"http://www.w3.org/2005/05/xmlmime\" xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\" xsi:noNamespaceSchemaLocation=\"http://www.roblox.com/roblox.xsd\" version=\"4\">",
            "\t<External>null</External>",
            "\t<External>nil</External>",
            "\t<Item class=\"ModuleScript\" referent=\"RBX0\">",
            "\t\t<Properties>",
            $"\t\t\t<string name=\"Name\">{escapedName}</string>",
            $"\t\t\t<ProtectedString name=\"Source\"><![CDATA[{escapedSource}]]></ProtectedString>",
            "\t\t</Properties>",
            "\t</Item>",
            "</roblox>",
            string.Empty);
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
