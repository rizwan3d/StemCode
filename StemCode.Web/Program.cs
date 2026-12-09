using System.Text.Json.Serialization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.HttpOverrides;
using StemCode.Infrastructure.WindowsSandbox;
using StemCode.Web;

if (WindowsSandboxRunnerInvocation.TryHandle(args, out int sandboxRunnerExitCode))
{
    Environment.ExitCode = sandboxRunnerExitCode;
    return;
}

if (args.Contains("--health-check", StringComparer.Ordinal))
{
    Environment.ExitCode = await WebSecurity.RunHealthCheckAsync();
    return;
}

WebApplicationBuilder builder = WebApplication.CreateBuilder(args);
builder.Configuration.AddJsonFile("websettings.json", optional: true, reloadOnChange: false);

builder.WebHost.ConfigureKestrel(options =>
{
    options.AddServerHeader = false;
    // 20 MB of attachments grows by a third as base64 inside the JSON body.
    options.Limits.MaxRequestBodySize = 40 * 1024 * 1024;
});
builder.Services.Configure<HostOptions>(options =>
{
    options.ShutdownTimeout = TimeSpan.FromSeconds(30);
    // A failure in a background service must never take the whole server down.
    options.BackgroundServiceExceptionBehavior = BackgroundServiceExceptionBehavior.Ignore;
});
builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter());
});
builder.Services.AddDataProtection()
    // A fixed application name keeps saved API keys readable if the app moves to another directory.
    .SetApplicationName("StemCode.Web")
    .PersistKeysToFileSystem(new DirectoryInfo(WebPaths.DataProtectionDirectory(builder.Configuration)));
if (WebSecurity.IsEnabled(builder.Configuration, "STEMCODE_WEB_TRUST_FORWARDED_HEADERS", "StemCodeWeb:TrustForwardedHeaders"))
{
    builder.Services.Configure<ForwardedHeadersOptions>(options =>
    {
        options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto | ForwardedHeaders.XForwardedHost;
        // Only enable this behind a reverse proxy you control: it trusts any proxy.
        options.KnownIPNetworks.Clear();
        options.KnownProxies.Clear();
    });
}
builder.Services.AddSingleton<WebStateStore>();
builder.Services.AddSingleton<WorkspaceBrowser>();
builder.Services.AddHttpClient("StemCode.ModelDiscovery", client =>
{
    client.Timeout = TimeSpan.FromSeconds(30);
    client.DefaultRequestHeaders.UserAgent.ParseAdd("StemCode.Web/1.0");
});
builder.Services.AddSingleton<WebModelDiscoveryService>();
builder.Services.AddSingleton<AgentJobService>();
builder.Services.AddHostedService(serviceProvider => serviceProvider.GetRequiredService<AgentJobService>());

WebApplication app = builder.Build();
WebPaths.EnsureUserHome(app.Logger);

if (WebSecurity.IsEnabled(builder.Configuration, "STEMCODE_WEB_TRUST_FORWARDED_HEADERS", "StemCodeWeb:TrustForwardedHeaders"))
    app.UseForwardedHeaders();

app.UseExceptionHandler(errorApp => errorApp.Run(async context =>
{
    Exception? exception = context.Features.Get<IExceptionHandlerFeature>()?.Error;
    (int status, string message) = exception switch
    {
        BadHttpRequestException bad => (bad.StatusCode, "The request was not valid."),
        _ => (StatusCodes.Status500InternalServerError, "An unexpected server error occurred. Check the server log for details.")
    };
    context.Response.StatusCode = status;
    await context.Response.WriteAsJsonAsync(new { error = message });
}));
app.UseStatusCodePages(async statusContext =>
{
    HttpContext context = statusContext.HttpContext;
    if (!context.Request.Path.StartsWithSegments("/api") || context.Response.HasStarted || context.Response.ContentLength > 0) return;
    string message = context.Response.StatusCode switch
    {
        StatusCodes.Status400BadRequest => "The request was not valid.",
        StatusCodes.Status404NotFound => "Not found.",
        StatusCodes.Status413PayloadTooLarge => "The request is too large.",
        StatusCodes.Status415UnsupportedMediaType => "Send the request as JSON.",
        _ => $"Request failed ({context.Response.StatusCode})."
    };
    await context.Response.WriteAsJsonAsync(new { error = message });
});

app.Use(WebSecurity.SecurityHeaders);

string? accessPassword = builder.Configuration["STEMCODE_WEB_PASSWORD"] ?? builder.Configuration["StemCodeWeb:AccessPassword"];
if (string.IsNullOrWhiteSpace(accessPassword))
{
    app.Logger.LogWarning("STEMCODE_WEB_PASSWORD is not set. The web interface has no HTTP authentication; bind only to a trusted loopback interface.");
}
else
{
    if (accessPassword.Length < 12)
        app.Logger.LogWarning("STEMCODE_WEB_PASSWORD is shorter than 12 characters. Use a long random password.");
    app.Use(WebSecurity.CreateBasicAuthentication(accessPassword));
}
app.Use(WebSecurity.RequireApiRequestHeader);

app.UseDefaultFiles();
app.UseStaticFiles(new StaticFileOptions
{
    OnPrepareResponse = context =>
    {
        string path = context.Context.Request.Path.Value ?? string.Empty;
        context.Context.Response.Headers.CacheControl =
            context.File.Name.Equals("index.html", StringComparison.OrdinalIgnoreCase) ? "no-store"
            : path.StartsWith("/lib/", StringComparison.OrdinalIgnoreCase) ? "public, max-age=31536000, immutable"
            : "no-cache";
    }
});

app.MapStemCodeApi();
app.MapWorkspaceToolsApi();
app.MapFallback(context =>
{
    // Unknown API routes get a JSON 404 instead of the page.
    if (context.Request.Path.StartsWithSegments("/api"))
    {
        context.Response.StatusCode = StatusCodes.Status404NotFound;
        return Task.CompletedTask;
    }
    Microsoft.Extensions.FileProviders.IFileInfo page = app.Environment.WebRootFileProvider.GetFileInfo("index.html");
    if (!page.Exists)
    {
        context.Response.StatusCode = StatusCodes.Status404NotFound;
        return Task.CompletedTask;
    }
    context.Response.Headers.CacheControl = "no-store";
    context.Response.ContentType = "text/html; charset=utf-8";
    return context.Response.SendFileAsync(page);
});

app.Lifetime.ApplicationStarted.Register(() =>
{
    WorkspaceBrowser browser = app.Services.GetRequiredService<WorkspaceBrowser>();
    app.Logger.LogInformation("StemCode Web is serving workspaces under {Roots}; data is stored in {DataDirectory}.",
        string.Join(", ", browser.Roots.Select(root => root.Path)), WebPaths.DataDirectory(builder.Configuration));
});

await app.RunAsync();
