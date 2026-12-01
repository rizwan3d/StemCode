using System.Text.Json;
using System.Text.Json.Nodes;
using StemCode.Application.Abstractions;

namespace StemCode.Infrastructure.Storage;

// Consent is stored outside repositories so a checkout cannot enable desktop access.
internal sealed class ComputerAccessSettings(IUserDataPathProvider paths) : IComputerAccessSettings
{
    private static readonly object Gate = new();
    private string SettingsPath => Path.Combine(
        Path.GetDirectoryName(paths.GetConfigurationFilePath())!, "computer-access.json");

    public ComputerAccessStatus GetStatus(string workspacePath)
    {
        lock (Gate)
        {
            try
            {
                JsonObject root = Read();
                JsonObject projects = GetProjects(root);
                foreach (var entry in projects)
                    _ = ReadFlag(projects, entry.Key);
                bool? global = ReadFlag(root, "global");
                bool? project = ReadFlag(projects, Normalize(workspacePath));
                return new ComputerAccessStatus(global, project,
                    string.Equals(Environment.GetEnvironmentVariable("STEMCODE_ENABLE_COMPUTER"), "1", StringComparison.Ordinal));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or ArgumentException)
            {
                return new ComputerAccessStatus(null, null, false, Valid: false);
            }
        }
    }

    public void SetGlobal(bool? enabled) => Update(root => SetFlag(root, "global", enabled));

    public void SetProject(string workspacePath, bool? enabled)
        => Update(root =>
        {
            JsonObject projects = GetProjects(root);
            SetFlag(projects, Normalize(workspacePath), enabled);
            if (!root.ContainsKey("projects"))
                root["projects"] = projects;
        });

    private void Update(Action<JsonObject> change)
    {
        lock (Gate)
        {
            string path = SettingsPath;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            // Serialize concurrent updates from separate StemCode processes as well.
            using FileStream fileLock = new(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            JsonObject root = Read();
            _ = ReadFlag(root, "global");
            JsonObject projects = GetProjects(root);
            foreach (var entry in projects)
                _ = ReadFlag(projects, entry.Key);
            change(root);
            string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temporary, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
                File.Move(temporary, path, overwrite: true);
            }
            finally
            {
                if (File.Exists(temporary))
                    File.Delete(temporary);
            }
        }
    }

    private JsonObject Read()
    {
        try
        {
            return JsonNode.Parse(File.ReadAllText(SettingsPath)) as JsonObject
                ?? throw new InvalidOperationException("Computer access settings must be a JSON object.");
        }
        catch (FileNotFoundException) { return new JsonObject(); }
        catch (DirectoryNotFoundException) { return new JsonObject(); }
    }

    private static JsonObject GetProjects(JsonObject root)
        => !root.ContainsKey("projects") ? new JsonObject() :
            root["projects"] as JsonObject ?? throw new InvalidOperationException("Invalid computer project settings.");

    private static bool? ReadFlag(JsonObject root, string name)
    {
        if (!root.ContainsKey(name))
            return null;
        if (root[name] is JsonValue value && value.TryGetValue<bool>(out bool enabled))
            return enabled;
        throw new InvalidOperationException("Invalid computer access setting.");
    }

    private static void SetFlag(JsonObject root, string name, bool? enabled)
    {
        if (enabled.HasValue)
            root[name] = enabled.Value;
        else
            root.Remove(name);
    }

    private static string Normalize(string path)
    {
        string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        return OperatingSystem.IsWindows() ? full.ToUpperInvariant() : full;
    }
}
