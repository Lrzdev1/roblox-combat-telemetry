namespace CombatTelemetry.Infrastructure;

public sealed class AppOptions
{
    public const int DefaultPort = 7878;

    public int Port { get; init; } = DefaultPort;
    public string DataDir { get; init; } = AppPaths.DefaultDataDir();
    public bool OpenBrowser { get; init; } = true;
    public bool EnableTray { get; init; } = true;
    public bool McpStdio { get; init; }

    /// <summary>Profile (id or name) to open instead of the last active one; not remembered for the next launch.</summary>
    public string? Profile { get; init; }

    public string BaseUrl => $"http://127.0.0.1:{Port}";

    public static AppOptions Parse(string[] args)
    {
        var port = DefaultPort;
        var dataDir = Environment.GetEnvironmentVariable("CT_DATA_DIR");
        var openBrowser = true;
        var enableTray = !string.Equals(Environment.GetEnvironmentVariable("CT_NO_TRAY"), "1", StringComparison.Ordinal);
        var mcpStdio = false;
        var profile = Environment.GetEnvironmentVariable("CT_PROFILE");

        if (int.TryParse(Environment.GetEnvironmentVariable("CT_PORT"), out var envPort))
        {
            port = envPort;
        }

        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--port" when i + 1 < args.Length && int.TryParse(args[i + 1], out var p):
                    port = p;
                    i++;
                    break;
                case "--data-dir" when i + 1 < args.Length:
                    dataDir = args[i + 1];
                    i++;
                    break;
                case "--profile" when i + 1 < args.Length:
                    profile = args[i + 1];
                    i++;
                    break;
                case "--no-browser":
                    openBrowser = false;
                    break;
                case "--no-tray":
                    enableTray = false;
                    break;
                case "--mcp":
                    mcpStdio = true;
                    openBrowser = false;
                    enableTray = false;
                    break;
            }
        }

        if (port is < 1024 or > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(args), $"Port {port} must be between 1024 and 65535.");
        }

        return new AppOptions
        {
            Port = port,
            DataDir = Path.GetFullPath(string.IsNullOrWhiteSpace(dataDir) ? AppPaths.DefaultDataDir() : dataDir),
            OpenBrowser = openBrowser,
            EnableTray = enableTray,
            McpStdio = mcpStdio,
            Profile = string.IsNullOrWhiteSpace(profile) ? null : profile.Trim(),
        };
    }
}

public static class AppPaths
{
    public static string DefaultDataDir()
    {
        if (OperatingSystem.IsWindows())
        {
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CombatTelemetry");
        }

        if (OperatingSystem.IsMacOS())
        {
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Application Support", "CombatTelemetry");
        }

        var xdg = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
        var root = string.IsNullOrWhiteSpace(xdg)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share")
            : xdg;
        return Path.Combine(root, "combat-telemetry");
    }
}
