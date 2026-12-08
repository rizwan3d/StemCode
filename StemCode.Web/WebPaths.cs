namespace StemCode.Web;

internal static class WebPaths
{
    public static string DataDirectory(IConfiguration configuration)
    {
        string configured = configuration["STEMCODE_WEB_DATA"] ?? configuration["StemCodeWeb:DataDirectory"] ?? "data";
        string path = Path.GetFullPath(configured, AppContext.BaseDirectory);
        Directory.CreateDirectory(path);
        return path;
    }

    public static string DataProtectionDirectory(IConfiguration configuration)
    {
        string path = Path.Combine(DataDirectory(configuration), "keys");
        Directory.CreateDirectory(path);
        return path;
    }
}
