namespace StemCode.Web;

internal static class WebPaths
{
    /// <summary>
    /// The directory for settings, keys, and conversations. A relative value is
    /// resolved against the content root (the project folder under <c>dotnet run</c>),
    /// not the build output, so a rebuild or clean never discards it.
    /// </summary>
    public static string DataDirectory(IConfiguration configuration)
    {
        string configured = configuration["STEMCODE_WEB_DATA"] ?? configuration["StemCodeWeb:DataDirectory"] ?? "data";
        string basePath = configuration[HostDefaults.ContentRootKey] is { Length: > 0 } contentRoot ? contentRoot : AppContext.BaseDirectory;
        string path = Path.GetFullPath(configured, basePath);
        Directory.CreateDirectory(path);
        return path;
    }

    public static string DataProtectionDirectory(IConfiguration configuration)
    {
        string path = Path.Combine(DataDirectory(configuration), "keys");
        Directory.CreateDirectory(path);
        return path;
    }

    /// <summary>
    /// StemCode keeps its own sessions, logs, MCP and profile settings under the
    /// user's home configuration folder. Containers often point HOME at a fresh
    /// volume path, so create it up front; otherwise session resume silently fails.
    /// </summary>
    public static void EnsureUserHome(ILogger logger)
    {
        string? home = Environment.GetEnvironmentVariable("HOME");
        if (string.IsNullOrWhiteSpace(home) || Directory.Exists(home)) return;
        try { Directory.CreateDirectory(home); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(exception, "HOME ({Home}) does not exist and cannot be created. StemCode sessions will not persist across restarts.", home);
        }
    }
}
