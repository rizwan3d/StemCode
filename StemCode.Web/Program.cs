using System.Text.Json.Serialization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http.Features;
using StemCode.Infrastructure.WindowsSandbox;
using StemCode.Web;

if (WindowsSandboxRunnerInvocation.TryHandle(args, out int sandboxRunnerExitCode))
{
    Environment.ExitCode = sandboxRunnerExitCode;
    return;
}

if (args.Contains("--health-check", StringComparer.Ordinal))
{
    try
    {
        using HttpClient client = new() { Timeout = TimeSpan.FromSeconds(4) };
        using HttpResponseMessage response = await client.GetAsync("http://127.0.0.1:8080/api/health");
        Environment.ExitCode = response.IsSuccessStatusCode ? 0 : 1;
    }
    catch
    {
        Environment.ExitCode = 1;
    }
    return;
}

WebApplicationBuilder builder = WebApplication.CreateBuilder(args);
builder.Configuration.AddJsonFile("websettings.json", optional: true, reloadOnChange: false);

builder.WebHost.ConfigureKestrel(options => options.AddServerHeader = false);
builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter());
});
builder.Services.Configure<FormOptions>(options => options.MultipartBodyLengthLimit = 25 * 1024 * 1024);
builder.Services.AddDataProtection()
    .PersistKeysToFileSystem(new DirectoryInfo(WebPaths.DataProtectionDirectory(builder.Configuration)));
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
string? accessPassword = builder.Configuration["STEMCODE_WEB_PASSWORD"] ?? builder.Configuration["StemCodeWeb:AccessPassword"];
if (string.IsNullOrWhiteSpace(accessPassword))
{
    app.Logger.LogWarning("STEMCODE_WEB_PASSWORD is not set. The web interface has no HTTP authentication; bind only to a trusted loopback interface.");
}
else
{
    app.Use(async (context, next) =>
    {
        if (context.Request.Path.StartsWithSegments("/api/health"))
        {
            await next();
            return;
        }

        string authorization = context.Request.Headers.Authorization.ToString();
        bool accepted = false;
        if (authorization.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                string decoded = Encoding.UTF8.GetString(Convert.FromBase64String(authorization[6..].Trim()));
                int separator = decoded.IndexOf(':');
                string supplied = separator >= 0 ? decoded[(separator + 1)..] : string.Empty;
                accepted = CryptographicOperations.FixedTimeEquals(
                    Encoding.UTF8.GetBytes(supplied),
                    Encoding.UTF8.GetBytes(accessPassword));
            }
            catch (FormatException) { }
        }

        if (!accepted)
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            context.Response.Headers.WWWAuthenticate = "Basic realm=\"StemCode Web\", charset=\"UTF-8\"";
            return;
        }

        await next();
    });
}
app.UseDefaultFiles();
app.UseStaticFiles(new StaticFileOptions
{
    OnPrepareResponse = context =>
    {
        if (context.File.Name.Equals("index.html", StringComparison.OrdinalIgnoreCase))
        {
            context.Context.Response.Headers.CacheControl = "no-store";
        }
    }
});

app.MapStemCodeApi();
app.MapFallbackToFile("index.html");

await app.RunAsync();
