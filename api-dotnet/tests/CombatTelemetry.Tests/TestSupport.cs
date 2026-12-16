using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using CombatTelemetry.Draining;
using CombatTelemetry.Ingestion;
using CombatTelemetry.OpenCloud;
using CombatTelemetry.Queries;
using CombatTelemetry.Storage;

namespace CombatTelemetry.Tests;

public sealed class ManualClock(DateTimeOffset start) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = start;
    public override DateTimeOffset GetUtcNow() => Now;
    public void Advance(TimeSpan by) => Now += by;
}

/// <summary>In-memory stand-in for Roblox Open Cloud Data Stores v2 (list/get/delete/patch by scope).</summary>
public sealed class FakeOpenCloud(ManualClock clock) : HttpMessageHandler
{
    public Dictionary<string, SortedDictionary<string, JsonNode>> Scopes { get; } = new(StringComparer.Ordinal);
    public List<string> Log { get; } = [];
    public int FailNextWith { get; set; }

    /// <summary>Runs before every request (e.g. to advance the clock or change _meta mid-cycle).</summary>
    public Action<HttpRequestMessage>? OnRequest { get; set; }
    public string ExpectedKey { get; set; } = "test-key";

    public void Put(string scope, string id, JsonNode value)
    {
        if (!Scopes.TryGetValue(scope, out var entries))
        {
            entries = new SortedDictionary<string, JsonNode>(StringComparer.Ordinal);
            Scopes[scope] = entries;
        }

        entries[id] = value;
    }

    public bool Has(string scope, string id) => Scopes.TryGetValue(scope, out var e) && e.ContainsKey(id);

    public JsonNode? Get(string scope, string id) => Scopes.TryGetValue(scope, out var e) && e.TryGetValue(id, out var v) ? v : null;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri!.AbsolutePath;
        var query = System.Web.HttpUtility.ParseQueryString(request.RequestUri.Query);
        Log.Add($"{request.Method} {Uri.UnescapeDataString(path)}");
        OnRequest?.Invoke(request);

        if (FailNextWith != 0)
        {
            var code = FailNextWith;
            FailNextWith = 0;
            return Respond((HttpStatusCode)code, new JsonObject { ["message"] = "injected" });
        }

        if (!request.Headers.TryGetValues("x-api-key", out var keys) || keys.Single() != ExpectedKey)
        {
            return Respond(HttpStatusCode.Unauthorized, new JsonObject { ["message"] = "bad key" });
        }

        // /cloud/v2/universes/{u}/data-stores/{ds}/scopes/{scope}/entries[/{id}]
        var segments = path.Trim('/').Split('/').Select(Uri.UnescapeDataString).ToArray();
        var scope = segments[7];
        var id = segments.Length > 9 ? segments[9] : null;

        if (request.Method == HttpMethod.Get && id is null)
        {
            var pageSize = int.Parse(query["maxPageSize"] ?? "10");
            var offset = int.Parse(query["pageToken"] ?? "0");
            var all = Scopes.TryGetValue(scope, out var entries) ? entries.Keys.ToList() : [];
            var page = all.Skip(offset).Take(pageSize).ToList();
            var body = new JsonObject
            {
                ["dataStoreEntries"] = new JsonArray(page.Select(k => (JsonNode)new JsonObject { ["path"] = $"{path}/{k}", ["id"] = k }).ToArray()),
                ["nextPageToken"] = offset + pageSize < all.Count ? (offset + pageSize).ToString() : string.Empty,
            };
            return Respond(HttpStatusCode.OK, body);
        }

        if (request.Method == HttpMethod.Get)
        {
            var value = Get(scope, id!);
            return value is null
                ? Respond(HttpStatusCode.NotFound, new JsonObject { ["message"] = "not found" })
                : Respond(HttpStatusCode.OK, new JsonObject { ["id"] = id, ["etag"] = "e1", ["value"] = value.DeepClone() });
        }

        if (request.Method == HttpMethod.Delete)
        {
            var removed = Scopes.TryGetValue(scope, out var entries) && entries.Remove(id!);
            return Respond(removed ? HttpStatusCode.OK : HttpStatusCode.NotFound, new JsonObject());
        }

        if (request.Method == HttpMethod.Patch)
        {
            var body = await request.Content!.ReadFromJsonAsync<JsonObject>(cancellationToken);
            Put(scope, id!, body!["value"]!.DeepClone());
            return Respond(HttpStatusCode.OK, new JsonObject { ["id"] = id });
        }

        return Respond(HttpStatusCode.MethodNotAllowed, new JsonObject());
    }

    private HttpResponseMessage Respond(HttpStatusCode code, JsonNode body)
    {
        var response = new HttpResponseMessage(code)
        {
            Content = new StringContent(body.ToJsonString(), System.Text.Encoding.UTF8, "application/json"),
        };
        response.Headers.Date = clock.Now;
        return response;
    }
}

/// <summary>A fresh SQLite database + all services wired like Program.cs, against <see cref="FakeOpenCloud"/>.</summary>
public sealed class Harness : IDisposable
{
    public string Dir { get; } = Path.Combine(Path.GetTempPath(), "ct-tests-" + Guid.NewGuid().ToString("N"));
    public ManualClock Clock { get; } = new(new DateTimeOffset(2026, 12, 8, 15, 7, 0, TimeSpan.Zero));
    public FakeOpenCloud Cloud { get; }
    public Database Db { get; }
    public SettingsStore Settings { get; }
    public KeyVault Vault { get; }
    public Ingestor Ingestor { get; }
    public TelemetryQueries Queries { get; }
    public SnapshotStore Snapshots { get; }
    public DrainerStatus Status { get; } = new();
    public Drainer Drainer { get; }
    public OpenCloudClient Client { get; }
    public DrainGate Gate { get; } = new();
    public ProfileStore Profiles { get; }
    public ProfileService ProfileService { get; }

    public Harness(bool configure = true)
    {
        Directory.CreateDirectory(Dir);
        Cloud = new FakeOpenCloud(Clock);
        Db = new Database(Path.Combine(Dir, "telemetry.db"));
        Db.Migrate();
        Settings = new SettingsStore(Db);
        Profiles = new ProfileStore(Dir, Clock);
        Vault = new KeyVault(Settings, () => Profiles.DirectoryOf(Profiles.ActiveId));
        Ingestor = new Ingestor(Db, Clock);
        Queries = new TelemetryQueries(Db, Clock, Settings);
        Snapshots = new SnapshotStore(Db, Clock);
        var client = Client = new OpenCloudClient(new HttpClient(Cloud) { BaseAddress = new Uri(OpenCloudClient.BaseUrl) }, new OpsLimiter(Clock, 100_000));
        ProfileService = new ProfileService(Profiles, Gate, Db, Settings, Vault, Status, Ingestor, client, Clock, NullLoggerFactory.Instance);
        Drainer = new Drainer(client, Ingestor, Settings, Vault, Status, Clock, NullLogger<Drainer>.Instance)
        {
            LeaseReadBackDelay = () => TimeSpan.Zero,
        };

        if (configure)
        {
            Settings.UniverseId = 42;
            Vault.Set("test-key");
        }
    }

    public DrainerService CreateService() => new(Drainer, Status, Gate, ProfileService, Clock, NullLogger<DrainerService>.Instance);

    public long NowS => Clock.Now.ToUnixTimeSeconds();

    public static string Scope(string prefix, long ws) => ScopeNames.ForHour(prefix, ScopeNames.HourStart(ws));

    /// <summary>Simulates what the Luau SDK writes: the batch JSON encoded as a string value.</summary>
    public static JsonNode SdkValue(BatchBuilder b) => JsonValue.Create(b.ToJsonString())!;

    public static BatchBuilder Batch(string src, string sid, long ws, int wl, int part, int confirmed, int rejected = 0)
    {
        var b = new BatchBuilder(src, sid, ws, wl, part, ws * 1000, sample: 1);
        for (var i = 0; i < confirmed; i++)
        {
            b.Add(EventTypes.HitConfirmed, "Katana", 20, 50, 60, 5, 1, 2, "m1", (ws * 1000) + i);
        }

        for (var i = 0; i < rejected; i++)
        {
            b.Add(EventTypes.HitRejected, "Katana", 0, 250, 60, 18, 1, 2, "m1", (ws * 1000) + 500 + i);
        }

        return b;
    }

    public MetaDocument? Meta()
    {
        var node = Cloud.Get(MetaDocument.Scope, MetaDocument.Key);
        return node is null ? null : MetaDocument.Parse(JsonDocument.Parse(node.ToJsonString()).RootElement);
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(Dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}
