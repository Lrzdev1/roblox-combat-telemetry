namespace CombatTelemetry.Infrastructure;

/// <summary>
/// The app only ever listens on 127.0.0.1, but a malicious web page in the user's browser can still try to reach it
/// (CSRF, DNS rebinding). This middleware:
///  - rejects any Host other than 127.0.0.1:port / localhost:port (DNS rebinding),
///  - rejects state-changing requests whose Origin is not the app itself (CSRF),
///  - requires a custom header on API calls, which browsers cannot send cross-origin without a CORS preflight
///    (and the app never answers preflights with CORS headers).
/// </summary>
public sealed class LocalOnlyMiddleware(RequestDelegate next, AppOptions options, IHostEnvironment env)
{
    private readonly HashSet<string> _hosts = new(StringComparer.OrdinalIgnoreCase)
    {
        $"127.0.0.1:{options.Port}",
        $"localhost:{options.Port}",
    };

    private readonly HashSet<string> _origins = BuildOrigins(options.Port, env.IsDevelopment());

    private static HashSet<string> BuildOrigins(int port, bool development)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            $"http://127.0.0.1:{port}",
            $"http://localhost:{port}",
        };
        if (development)
        {
            // Vite dev server (npm run dev) proxies /api to this app.
            set.Add("http://localhost:5173");
            set.Add("http://127.0.0.1:5173");
        }

        return set;
    }

    public async Task InvokeAsync(HttpContext ctx)
    {
        var request = ctx.Request;
        if (!_hosts.Contains(request.Host.Value ?? string.Empty))
        {
            ctx.Response.StatusCode = StatusCodes.Status421MisdirectedRequest;
            await ctx.Response.WriteAsync("Host not allowed.");
            return;
        }

        var path = request.Path;
        if (path.StartsWithSegments("/api"))
        {
            if (HttpMethods.IsOptions(request.Method))
            {
                // No CORS, ever.
                ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }

            var origin = request.Headers.Origin.ToString();
            var isRead = HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method);
            if (!isRead && origin.Length > 0 && !_origins.Contains(origin))
            {
                ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                await ctx.Response.WriteAsync("Origin not allowed.");
                return;
            }

            var isIngest = path.StartsWithSegments("/api/v1/ingest");
            var isPublicSdk = isRead && path.StartsWithSegments("/api/sdk");
            if (isIngest)
            {
                if (string.IsNullOrEmpty(request.Headers["X-CT-Client"]))
                {
                    ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                    await ctx.Response.WriteAsync("Missing X-CT-Client header.");
                    return;
                }
            }
            else if (!isPublicSdk && request.Headers["X-CT"] != "1")
            {
                ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                await ctx.Response.WriteAsync("Missing X-CT header.");
                return;
            }
        }
        else if (path.StartsWithSegments("/mcp"))
        {
            if (HttpMethods.IsOptions(request.Method))
            {
                ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }

            var origin = request.Headers.Origin.ToString();
            if (origin.Length > 0 && !_origins.Contains(origin))
            {
                ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                await ctx.Response.WriteAsync("Origin not allowed.");
                return;
            }

            var contentType = request.ContentType ?? string.Empty;
            if (!HttpMethods.IsPost(request.Method) || !contentType.Contains("application/json", StringComparison.OrdinalIgnoreCase))
            {
                ctx.Response.StatusCode = StatusCodes.Status415UnsupportedMediaType;
                await ctx.Response.WriteAsync("MCP endpoint requires POST with application/json.");
                return;
            }
        }

        var headers = ctx.Response.Headers;
        headers["X-Content-Type-Options"] = "nosniff";
        headers["X-Frame-Options"] = "DENY";
        headers["Referrer-Policy"] = "no-referrer";
        headers["Content-Security-Policy"] =
            "default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; " +
            "font-src 'self' data:; connect-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'self'";

        await next(ctx);
    }
}
