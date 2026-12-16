using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.FileProviders;
using CombatTelemetry.Api;
using CombatTelemetry.Demo;
using CombatTelemetry.Draining;
using CombatTelemetry.Infrastructure;
using CombatTelemetry.Ingestion;
using CombatTelemetry.Mcp;
using CombatTelemetry.OpenCloud;
using CombatTelemetry.Queries;
using CombatTelemetry.Storage;
using CombatTelemetry.Studio;

var options = AppOptions.Parse(args);
Directory.CreateDirectory(options.DataDir);

var profileStore = new ProfileStore(options.DataDir, TimeProvider.System);
if (options.Profile is { } requested)
{
    var chosen = profileStore.Find(requested);
    if (chosen is null)
    {
        Console.Error.WriteLine($"Profile '{requested}' not found. Known profiles: {string.Join(", ", profileStore.List().Select(p => p.Name))}.");
        return 1;
    }

    profileStore.SetActive(chosen.Id, persist: false);
}

string ActiveProfileDir() => profileStore.DirectoryOf(profileStore.ActiveId);

if (options.McpStdio)
{
    var db = new Database(profileStore.DatabasePathOf(profileStore.ActiveId));
    db.Migrate();
    var settingsStore = new SettingsStore(db);
    var keyVault = new KeyVault(settingsStore, ActiveProfileDir);
    var queries = new TelemetryQueries(db, TimeProvider.System, settingsStore);
    var snapshots = new SnapshotStore(db, TimeProvider.System);
    var mcp = new McpHandler(options, settingsStore, queries, keyVault, snapshots: snapshots);
    using var cts = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) =>
    {
        e.Cancel = true;
        cts.Cancel();
    };
    await McpHandler.RunStdioAsync(mcp, Console.In, Console.Out, cts.Token);
    return 0;
}

// Single instance: if the app is already running on this port, just open the dashboard and exit.
if (!PortIsFree(options.Port))
{
    if (await IsOurAppAsync(options))
    {
        if (options.OpenBrowser)
        {
            using var loggerFactory = LoggerFactory.Create(b => b.AddConsole());
            BrowserLauncher.Open(options.BaseUrl, loggerFactory.CreateLogger("Startup"));
        }

        Console.WriteLine($"Combat Telemetry is already running at {options.BaseUrl}");
        return 0;
    }

    Console.Error.WriteLine($"Port {options.Port} is in use by another program. Start with --port <number>.");
    return 1;
}

var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = AppContext.BaseDirectory,
});

if (builder.Environment.IsDevelopment())
{
    // dotnet run: content root = project folder so the dev SDK files resolve from the repo.
    builder.Environment.ContentRootPath = Directory.GetCurrentDirectory();
}

builder.WebHost.ConfigureKestrel(k =>
{
    k.Listen(IPAddress.Loopback, options.Port);
    k.AddServerHeader = false;
});
builder.Logging.AddProvider(new FileLoggerProvider(Path.Combine(options.DataDir, "logs")));

var services = builder.Services;
services.AddSingleton(options);
services.AddSingleton(TimeProvider.System);
services.AddSingleton(profileStore);
services.AddSingleton(_ => new Database(profileStore.DatabasePathOf(profileStore.ActiveId)));
services.AddSingleton<SettingsStore>();
services.AddSingleton(sp => new KeyVault(sp.GetRequiredService<SettingsStore>(), ActiveProfileDir));
services.AddSingleton<Ingestor>();
services.AddSingleton<TelemetryQueries>();
services.AddSingleton<SnapshotStore>();
services.AddSingleton<DemoGenerator>();
services.AddSingleton<SdkFiles>();
services.AddSingleton<PluginInstaller>();
services.AddSingleton<DrainerStatus>();
services.AddSingleton<DrainGate>();
services.AddSingleton<ProfileService>();
services.AddSingleton(sp => new OpsLimiter(sp.GetRequiredService<TimeProvider>(), 60));
services.AddSingleton(sp =>
{
    var http = new HttpClient(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) })
    {
        BaseAddress = new Uri(OpenCloudClient.BaseUrl),
        Timeout = TimeSpan.FromSeconds(30),
    };
    http.DefaultRequestHeaders.UserAgent.ParseAdd($"CombatTelemetry/{Endpoints.Version}");
    return new OpenCloudClient(http, sp.GetRequiredService<OpsLimiter>());
});
services.AddSingleton<Drainer>();
services.AddSingleton<DrainerService>();
services.AddHostedService(sp => sp.GetRequiredService<DrainerService>());
services.AddHostedService<RetentionService>();
services.AddSingleton<SettingsService>();
services.AddSingleton<McpHandler>();
services.ConfigureHttpJsonOptions(o =>
{
    o.SerializerOptions.PropertyNameCaseInsensitive = true;
    o.SerializerOptions.NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowReadingFromString;
});

var app = builder.Build();
app.Services.GetRequiredService<Database>().Migrate();

app.UseMiddleware<LocalOnlyMiddleware>();

var physicalWebRoot = Path.Combine(app.Environment.ContentRootPath, "wwwroot");
var webRoot = app.Environment.IsDevelopment() && File.Exists(Path.Combine(physicalWebRoot, "index.html"))
    ? new PhysicalFileProvider(physicalWebRoot) // dev: pick up `npm run build` output without rebuilding .NET
    : LoadWebRoot(app.Logger);
app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = webRoot });
app.UseStaticFiles(new StaticFileOptions { FileProvider = webRoot });

Endpoints.Map(app);
McpHandler.MapHttp(app);
app.MapFallbackToFile("index.html", new StaticFileOptions { FileProvider = webRoot });

app.Lifetime.ApplicationStarted.Register(() =>
{
    app.Logger.LogInformation("Combat Telemetry {Version} running at {Url} (data: {DataDir})", Endpoints.Version, options.BaseUrl, options.DataDir);
    if (options.OpenBrowser)
    {
        BrowserLauncher.Open(options.BaseUrl, app.Logger);
    }
});

var trayActions = new SystemTray.Actions(
    OpenDashboard: () => BrowserLauncher.Open(options.BaseUrl, app.Logger),
    OpenDataFolder: () => BrowserLauncher.Open(ActiveProfileDir(), app.Logger),
    Quit: () => app.Lifetime.StopApplication());

if (OperatingSystem.IsMacOS() && options.EnableTray)
{
    await app.StartAsync();
    if (!SystemTray.TryRunMacOsMainLoop(options, trayActions, app.Lifetime.ApplicationStopping, app.Logger))
    {
        await app.WaitForShutdownAsync();
    }

    await app.StopAsync();
    return 0;
}

using var tray = SystemTray.StartBackground(options, trayActions, app.Logger);
await app.RunAsync();
return 0;

static IFileProvider LoadWebRoot(ILogger logger)
{
    try
    {
        return new ManifestEmbeddedFileProvider(typeof(Program).Assembly, "wwwroot");
    }
    catch (InvalidOperationException)
    {
        logger.LogWarning("Dashboard UI is not bundled in this build (run `npm run build` in web/). The API still works.");
        return new NullFileProvider();
    }
}

static bool PortIsFree(int port)
{
    try
    {
        using var listener = new TcpListener(IPAddress.Loopback, port);
        listener.Start();
        listener.Stop();
        return true;
    }
    catch (SocketException)
    {
        return false;
    }
}

static async Task<bool> IsOurAppAsync(AppOptions options)
{
    try
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{options.BaseUrl}/api/status");
        request.Headers.Add("X-CT", "1");
        using var response = await http.SendAsync(request);
        return response.IsSuccessStatusCode;
    }
    catch (Exception)
    {
        return false;
    }
}

public partial class Program;
