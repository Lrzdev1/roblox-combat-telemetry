using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CombatTelemetry.OpenCloud;

/// <summary>Which experience / data store to talk to, and with which key.</summary>
public sealed record OpenCloudTarget(long UniverseId, string DataStoreName, string ApiKey);

public sealed record EntryListPage(IReadOnlyList<string> EntryIds, string? NextPageToken, DateTimeOffset ServerTime);

public sealed record EntryValue(JsonElement Value, string? Etag, DateTimeOffset ServerTime);

public sealed class OpenCloudException(string message, HttpStatusCode? status, TimeSpan? retryAfter = null) : Exception(message)
{
    public HttpStatusCode? Status { get; } = status;
    public TimeSpan? RetryAfter { get; } = retryAfter;
    public bool IsAuth => Status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden;
    public bool IsTransient => Status is null or HttpStatusCode.TooManyRequests or >= HttpStatusCode.InternalServerError or HttpStatusCode.RequestTimeout;
}

/// <summary>
/// Thin client for Roblox Open Cloud Data Stores v2 (https://create.roblox.com/docs/cloud/reference/features/storage).
/// Every call goes through <see cref="OpsLimiter"/> so the drain never competes with the game's own data store budget.
/// </summary>
public sealed class OpenCloudClient(HttpClient http, OpsLimiter limiter)
{
    public const string BaseUrl = "https://apis.roblox.com/";

    private static string StorePath(OpenCloudTarget t) =>
        $"cloud/v2/universes/{t.UniverseId}/data-stores/{Uri.EscapeDataString(t.DataStoreName)}";

    private static string EntriesPath(OpenCloudTarget t, string scope) =>
        $"{StorePath(t)}/scopes/{Uri.EscapeDataString(scope)}/entries";

    /// <summary>Lists entry ids of one scope (metadata only). A missing data store/scope is an empty page.</summary>
    public async Task<EntryListPage> ListEntriesAsync(OpenCloudTarget t, string scope, string? pageToken, int pageSize, CancellationToken ct)
    {
        var url = $"{EntriesPath(t, scope)}?maxPageSize={Math.Clamp(pageSize, 1, 256)}";
        if (!string.IsNullOrEmpty(pageToken))
        {
            url += "&pageToken=" + Uri.EscapeDataString(pageToken);
        }

        using var response = await SendAsync(t, HttpMethod.Get, url, null, ct);
        var serverTime = ServerTime(response);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return new EntryListPage([], null, serverTime);
        }

        await EnsureSuccessAsync(response, ct);
        using var doc = await ReadJsonAsync(response, ct);
        var ids = new List<string>();
        if (doc.RootElement.TryGetProperty("dataStoreEntries", out var entries) && entries.ValueKind == JsonValueKind.Array)
        {
            foreach (var entry in entries.EnumerateArray())
            {
                var id = EntryId(entry);
                if (id is not null)
                {
                    ids.Add(id);
                }
            }
        }

        string? next = null;
        if (doc.RootElement.TryGetProperty("nextPageToken", out var tokenEl) && tokenEl.ValueKind == JsonValueKind.String)
        {
            next = tokenEl.GetString();
            if (string.IsNullOrEmpty(next))
            {
                next = null;
            }
        }

        return new EntryListPage(ids, next, serverTime);
    }

    /// <summary>Gets one entry. Returns null when it does not exist.</summary>
    public async Task<EntryValue?> GetEntryAsync(OpenCloudTarget t, string scope, string entryId, CancellationToken ct)
    {
        using var response = await SendAsync(t, HttpMethod.Get, $"{EntriesPath(t, scope)}/{Uri.EscapeDataString(entryId)}", null, ct);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        await EnsureSuccessAsync(response, ct);
        using var doc = await ReadJsonAsync(response, ct);
        var root = doc.RootElement;
        if (!root.TryGetProperty("value", out var value))
        {
            throw new OpenCloudException("Entry response has no 'value'.", response.StatusCode);
        }

        string? etag = root.TryGetProperty("etag", out var etagEl) && etagEl.ValueKind == JsonValueKind.String ? etagEl.GetString() : null;
        return new EntryValue(value.Clone(), etag, ServerTime(response));
    }

    /// <summary>Deletes one entry. Missing entries count as deleted.</summary>
    public async Task DeleteEntryAsync(OpenCloudTarget t, string scope, string entryId, CancellationToken ct)
    {
        using var response = await SendAsync(t, HttpMethod.Delete, $"{EntriesPath(t, scope)}/{Uri.EscapeDataString(entryId)}", null, ct);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return;
        }

        await EnsureSuccessAsync(response, ct);
    }

    /// <summary>Creates or replaces an entry with a JSON value (PATCH ... ?allowMissing=true).</summary>
    public async Task PutEntryAsync(OpenCloudTarget t, string scope, string entryId, JsonNode value, CancellationToken ct)
    {
        var body = new JsonObject { ["value"] = value.DeepClone() };
        var url = $"{EntriesPath(t, scope)}/{Uri.EscapeDataString(entryId)}?allowMissing=true";
        using var response = await SendAsync(t, HttpMethod.Patch, url, JsonContent.Create(body), ct);
        await EnsureSuccessAsync(response, ct);
    }

    private async Task<HttpResponseMessage> SendAsync(OpenCloudTarget t, HttpMethod method, string url, HttpContent? content, CancellationToken ct)
    {
        await limiter.WaitAsync(ct);
        using var request = new HttpRequestMessage(method, url) { Content = content };
        request.Headers.TryAddWithoutValidation("x-api-key", t.ApiKey);
        try
        {
            return await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        }
        catch (HttpRequestException ex)
        {
            throw new OpenCloudException("Network error talking to Roblox Open Cloud: " + ex.Message, null);
        }
        catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new OpenCloudException("Timed out talking to Roblox Open Cloud: " + ex.Message, HttpStatusCode.RequestTimeout);
        }
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        string detail;
        try
        {
            detail = await response.Content.ReadAsStringAsync(ct);
            if (detail.Length > 300)
            {
                detail = detail[..300];
            }
        }
        catch (HttpRequestException)
        {
            detail = string.Empty;
        }

        TimeSpan? retryAfter = response.Headers.RetryAfter?.Delta
            ?? (response.Headers.RetryAfter?.Date is { } date ? date - DateTimeOffset.UtcNow : null);

        var message = response.StatusCode switch
        {
            HttpStatusCode.Unauthorized => "API key rejected (401). It may be wrong, revoked, or expired after 60 days without use.",
            HttpStatusCode.Forbidden => "API key lacks permission (403). Grant list/read/create/update/delete on this experience and data store.",
            HttpStatusCode.TooManyRequests => "Rate limited by Roblox (429).",
            _ => $"Open Cloud returned {(int)response.StatusCode}.",
        };
        if (detail.Length > 0)
        {
            message += " " + detail;
        }

        throw new OpenCloudException(message, response.StatusCode, retryAfter);
    }

    private static async Task<JsonDocument> ReadJsonAsync(HttpResponseMessage response, CancellationToken ct)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        return await JsonDocument.ParseAsync(stream, cancellationToken: ct);
    }

    private static string? EntryId(JsonElement entry)
    {
        if (entry.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String)
        {
            return idEl.GetString();
        }

        // Fall back to the last path segment (…/entries/{id}).
        if (entry.TryGetProperty("path", out var pathEl) && pathEl.ValueKind == JsonValueKind.String)
        {
            var path = pathEl.GetString() ?? string.Empty;
            var i = path.LastIndexOf('/');
            return i >= 0 && i < path.Length - 1 ? Uri.UnescapeDataString(path[(i + 1)..]) : null;
        }

        return null;
    }

    private static DateTimeOffset ServerTime(HttpResponseMessage response) =>
        response.Headers.Date ?? DateTimeOffset.UtcNow;
}

/// <summary>Sliding-window limiter: at most N Open Cloud operations per minute.</summary>
public sealed class OpsLimiter(TimeProvider time, int opsPerMinute = 60)
{
    private readonly Queue<DateTimeOffset> _stamps = new();
    private readonly SemaphoreSlim _gate = new(1, 1);

    public int OpsPerMinute { get; set; } = opsPerMinute;

    public async Task WaitAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            while (true)
            {
                var now = time.GetUtcNow();
                while (_stamps.Count > 0 && now - _stamps.Peek() >= TimeSpan.FromMinutes(1))
                {
                    _stamps.Dequeue();
                }

                if (_stamps.Count < Math.Max(1, OpsPerMinute))
                {
                    _stamps.Enqueue(now);
                    return;
                }

                var wait = _stamps.Peek() + TimeSpan.FromMinutes(1) - now;
                await Task.Delay(wait > TimeSpan.Zero ? wait : TimeSpan.FromMilliseconds(10), time, ct);
            }
        }
        finally
        {
            _gate.Release();
        }
    }
}
