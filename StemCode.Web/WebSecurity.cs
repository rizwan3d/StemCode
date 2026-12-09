using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace StemCode.Web;

/// <summary>Authentication, request-forgery protection, and response headers for the web host.</summary>
public static class WebSecurity
{
    /// <summary>
    /// Header the page sends with every state-changing API request. Browsers only
    /// let a cross-site page set a custom header after a CORS preflight, which this
    /// server never approves, so the check blocks cross-site request forgery even
    /// though Basic authentication credentials are sent automatically.
    /// </summary>
    public const string ApiRequestHeader = "X-StemCode-Request";

    private const int MaxFailures = 10;
    private static readonly TimeSpan FailureWindow = TimeSpan.FromMinutes(5);

    public static bool IsEnabled(IConfiguration configuration, string environmentKey, string settingKey) =>
        bool.TryParse(configuration[environmentKey] ?? configuration[settingKey], out bool enabled) && enabled;

    public static async Task SecurityHeaders(HttpContext context, Func<Task> next)
    {
        IHeaderDictionary headers = context.Response.Headers;
        headers["X-Content-Type-Options"] = "nosniff";
        headers["X-Frame-Options"] = "DENY";
        headers["Referrer-Policy"] = "no-referrer";
        headers["Permissions-Policy"] = "camera=(), geolocation=(), payment=(), usb=()";
        headers["Cross-Origin-Opener-Policy"] = "same-origin";
        headers["Content-Security-Policy"] =
            "default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data: blob:; " +
            "connect-src 'self'; font-src 'self' data:; media-src 'self' blob:; object-src 'none'; base-uri 'none'; " +
            "form-action 'self'; frame-ancestors 'none'";
        await next();
    }

    public static async Task RequireApiRequestHeader(HttpContext context, Func<Task> next)
    {
        if (context.Request.Path.StartsWithSegments("/api") &&
            !HttpMethods.IsGet(context.Request.Method) &&
            !HttpMethods.IsHead(context.Request.Method) &&
            !HttpMethods.IsOptions(context.Request.Method) &&
            context.Request.Headers[ApiRequestHeader] != "1")
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await context.Response.WriteAsJsonAsync(new { error = "Request rejected: missing StemCode request header." });
            return;
        }
        await next();
    }

    /// <summary>
    /// HTTP Basic authentication against a single shared password (any user name).
    /// Repeated failures from one address are refused for a few minutes.
    /// </summary>
    public static Func<HttpContext, Func<Task>, Task> CreateBasicAuthentication(string password)
    {
        byte[] expected = SHA256.HashData(Encoding.UTF8.GetBytes(password));
        ConcurrentDictionary<string, FailureWindowState> failures = new(StringComparer.Ordinal);

        return async (context, next) =>
        {
            if (context.Request.Path.StartsWithSegments("/api/health"))
            {
                await next();
                return;
            }

            string client = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
            DateTimeOffset now = DateTimeOffset.UtcNow;
            if (failures.TryGetValue(client, out FailureWindowState? state) && state.IsLocked(now))
            {
                context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                context.Response.Headers.RetryAfter = ((int)Math.Ceiling((state.WindowStart + FailureWindow - now).TotalSeconds)).ToString(System.Globalization.CultureInfo.InvariantCulture);
                return;
            }

            if (TryReadPassword(context.Request.Headers.Authorization.ToString(), out string supplied) &&
                CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.UTF8.GetBytes(supplied)), expected))
            {
                failures.TryRemove(client, out _);
                await next();
                return;
            }

            // A request without credentials is the browser asking for them; only wrong passwords count.
            if (!string.IsNullOrEmpty(context.Request.Headers.Authorization))
            {
                FailureWindowState updated = failures.AddOrUpdate(client, _ => new FailureWindowState(now, 1), (_, existing) => existing.Record(now));
                if (updated.Count == MaxFailures)
                    context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("StemCode.Web.Authentication")
                        .LogWarning("Blocking {Client} for {Minutes} minutes after repeated failed sign-ins.", client, FailureWindow.TotalMinutes);
                if (failures.Count > 10_000) Prune(failures, now);
            }

            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            context.Response.Headers.WWWAuthenticate = "Basic realm=\"StemCode Web\", charset=\"UTF-8\"";
        };
    }

    private static bool TryReadPassword(string authorization, out string password)
    {
        password = string.Empty;
        if (!authorization.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase)) return false;
        try
        {
            string decoded = Encoding.UTF8.GetString(Convert.FromBase64String(authorization[6..].Trim()));
            int separator = decoded.IndexOf(':');
            if (separator < 0) return false;
            password = decoded[(separator + 1)..];
            return true;
        }
        catch (FormatException) { return false; }
    }

    private static void Prune(ConcurrentDictionary<string, FailureWindowState> failures, DateTimeOffset now)
    {
        foreach ((string key, FailureWindowState value) in failures)
            if (now - value.WindowStart > FailureWindow) failures.TryRemove(key, out _);
    }

    private sealed record FailureWindowState(DateTimeOffset WindowStart, int Count)
    {
        public bool IsLocked(DateTimeOffset now) => Count >= MaxFailures && now - WindowStart < FailureWindow;

        public FailureWindowState Record(DateTimeOffset now) =>
            now - WindowStart > FailureWindow ? new FailureWindowState(now, 1) : this with { Count = Count + 1 };
    }

    /// <summary>
    /// Used by the container HEALTHCHECK. Probes STEMCODE_WEB_HEALTH_URL, or the
    /// local HTTP port from ASPNETCORE_HTTP_PORTS / ASPNETCORE_URLS (default 8080).
    /// </summary>
    public static async Task<int> RunHealthCheckAsync()
    {
        string url = Environment.GetEnvironmentVariable("STEMCODE_WEB_HEALTH_URL") is { Length: > 0 } configured
            ? configured
            : $"http://127.0.0.1:{ResolveLocalPort()}/api/health";
        try
        {
            using HttpClient client = new() { Timeout = TimeSpan.FromSeconds(4) };
            using HttpResponseMessage response = await client.GetAsync(url);
            return response.IsSuccessStatusCode ? 0 : 1;
        }
        catch
        {
            return 1;
        }
    }

    internal static int ResolveLocalPort()
    {
        string? ports = Environment.GetEnvironmentVariable("ASPNETCORE_HTTP_PORTS");
        if (ports?.Split([';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() is { } first &&
            int.TryParse(first, out int httpPort))
            return httpPort;

        foreach (string url in (Environment.GetEnvironmentVariable("ASPNETCORE_URLS") ?? string.Empty)
                     .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) continue;
            int colon = url.LastIndexOf(':');
            if (colon > "http://".Length && int.TryParse(url[(colon + 1)..].TrimEnd('/'), out int port)) return port;
        }

        return 8080;
    }
}
