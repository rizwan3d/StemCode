using System.Text.Json;
using System.Text.Json.Nodes;
using StemCode.Infrastructure.Storage;

namespace StemCode.Web;

public sealed record McpServerEntry(string Name, string Scope, string SourcePath, JsonObject Config, bool Enabled, string Transport, bool Overridden);

public sealed record McpConfigListing(string UserPath, string? WorkspacePath, IReadOnlyList<McpServerEntry> Servers);

public sealed record SaveMcpServerRequest(string Scope, string? Workspace, JsonObject Config, string? PreviousName = null);

/// <summary>
/// Reads and edits the <c>mcpServers</c> section of StemCode's <c>agent-profile.json</c>
/// files: the server user's file and a workspace's <c>.stemcode/agent-profile.json</c>,
/// the same files the CLI reads. Every other key in those files is kept as it is.
/// </summary>
public static class WebMcpConfig
{
    public const string UserScope = "user";
    public const string WorkspaceScope = "workspace";
    private const string SectionName = "mcpServers";
    /// <summary>Stands in for a secret value the browser is not shown; saving it keeps the stored value.</summary>
    public const string KeepSecret = "********";
    private static readonly string[] SecretMaps = ["env", "httpHeaders"];
    private static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = true };
    private static readonly SemaphoreSlim WriteLock = new(1, 1);

    /// <summary>Keys StemCode understands for one server (see McpServerProfileDocument).</summary>
    private static readonly HashSet<string> KnownKeys = new(StringComparer.Ordinal)
    {
        "command", "args", "env", "envVars", "cwd", "url", "bearerTokenEnvVar", "httpHeaders", "envHttpHeaders",
        "enabled", "required", "startupTimeoutSeconds", "toolTimeoutSeconds", "enabledTools", "disabledTools",
        "defaultToolsApprovalMode", "toolApprovalModes", "tools"
    };

    public static string UserConfigPath() => Path.GetFullPath(new UserDataPathProvider().GetConfigurationFilePath());

    public static string WorkspaceConfigPath(string workspace) => Path.Combine(Path.GetFullPath(workspace), ".stemcode", "agent-profile.json");

    public static McpConfigListing List(string? workspace, string? userPathOverride = null)
    {
        string userPath = userPathOverride ?? UserConfigPath();
        string? workspacePath = string.IsNullOrWhiteSpace(workspace) ? null : WorkspaceConfigPath(workspace);
        List<McpServerEntry> servers = [];
        HashSet<string> workspaceNames = new(StringComparer.OrdinalIgnoreCase);
        if (workspacePath is not null && !workspacePath.Equals(userPath, StringComparison.OrdinalIgnoreCase))
        {
            foreach ((string name, JsonObject config) in ReadSection(workspacePath))
            {
                workspaceNames.Add(name);
                servers.Add(Entry(name, WorkspaceScope, workspacePath, Mask(config), overridden: false));
            }
        }
        foreach ((string name, JsonObject config) in ReadSection(userPath))
            servers.Add(Entry(name, UserScope, userPath, Mask(config), overridden: workspaceNames.Contains(name)));

        return new McpConfigListing(userPath, workspacePath, servers
            .OrderBy(server => server.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(server => server.Scope == WorkspaceScope ? 0 : 1)
            .ToArray());
    }

    public static async Task<McpServerEntry> SaveAsync(string name, string path, string scope, JsonObject config, string? previousName, CancellationToken cancellationToken)
    {
        name = ValidateName(name);
        JsonObject normalized = Normalize(config);
        await WriteLock.WaitAsync(cancellationToken);
        try
        {
            JsonObject root = await LoadRootAsync(path, cancellationToken);
            JsonObject section = root[SectionName] as JsonObject ?? [];
            root[SectionName] = section;
            JsonObject? stored = section[FindKey(section, previousName ?? name) ?? name] as JsonObject;
            RestoreSecrets(normalized, stored);
            if (!string.IsNullOrWhiteSpace(previousName) && !previousName.Equals(name, StringComparison.Ordinal))
            {
                if (FindKey(section, name) is { } clash && !clash.Equals(previousName, StringComparison.OrdinalIgnoreCase)) throw new ArgumentException($"An MCP server named '{name}' already exists in this file.");
                if (FindKey(section, previousName) is { } oldKey) section.Remove(oldKey);
            }
            if (FindKey(section, name) is { } existing && existing != name) section.Remove(existing);
            section[name] = normalized;
            await WriteRootAsync(path, root, cancellationToken);
        }
        finally { WriteLock.Release(); }
        return Entry(name, scope, path, Mask(normalized), overridden: false);
    }

    public static async Task<bool> DeleteAsync(string name, string path, CancellationToken cancellationToken)
    {
        await WriteLock.WaitAsync(cancellationToken);
        try
        {
            if (!File.Exists(path)) return false;
            JsonObject root = await LoadRootAsync(path, cancellationToken);
            if (root[SectionName] is not JsonObject section || FindKey(section, name) is not { } key) return false;
            section.Remove(key);
            await WriteRootAsync(path, root, cancellationToken);
            return true;
        }
        finally { WriteLock.Release(); }
    }

    public static string ValidateName(string? name)
    {
        string value = (name ?? string.Empty).Trim();
        if (value.Length is 0 or > 64 || !value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.'))
            throw new ArgumentException("Server names may use letters, digits, '-', '_' and '.', up to 64 characters.");
        return value;
    }

    /// <summary>Checks a server definition the way StemCode will read it and drops empty values.</summary>
    public static JsonObject Normalize(JsonObject config)
    {
        ArgumentNullException.ThrowIfNull(config);
        JsonObject result = [];
        foreach ((string key, JsonNode? value) in config)
        {
            if (!KnownKeys.Contains(key)) throw new ArgumentException($"Unknown MCP server setting '{key}'.");
            if (value is null) continue;
            if (value is JsonValue scalar && scalar.TryGetValue(out string? text) && string.IsNullOrWhiteSpace(text)) continue;
            if (value is JsonArray { Count: 0 } || value is JsonObject { Count: 0 }) continue;
            result[key] = value.DeepClone();
        }

        bool hasCommand = result["command"] is JsonValue command && command.TryGetValue(out string? commandText) && !string.IsNullOrWhiteSpace(commandText);
        bool hasUrl = result["url"] is JsonValue url && url.TryGetValue(out string? urlText) && !string.IsNullOrWhiteSpace(urlText);
        if (hasCommand == hasUrl)
            throw new ArgumentException("Set either a command (stdio server) or a URL (HTTP server).");
        if (hasUrl && !IsHttp(result["url"]!.GetValue<string>()))
            throw new ArgumentException("The server URL must be an absolute http or https URL.");

        // Round-trip through StemCode's own reader shape so type mistakes surface here, not at agent start.
        try
        {
            JsonSerializer.Deserialize(new JsonObject { [SectionName] = new JsonObject { ["check"] = result.DeepClone() } }.ToJsonString(),
                OnboardingStorageJsonContext.Default.AgentProfileConfigurationDocument);
        }
        catch (JsonException exception)
        {
            throw new ArgumentException($"The server settings are not valid: {exception.Message}");
        }
        return result;
    }

    private static JsonObject Mask(JsonObject config)
    {
        JsonObject copy = (JsonObject)config.DeepClone();
        foreach (string map in SecretMaps)
            if (copy[map] is JsonObject values)
                foreach (string key in values.Select(item => item.Key).ToArray()) values[key] = KeepSecret;
        return copy;
    }

    private static void RestoreSecrets(JsonObject config, JsonObject? stored)
    {
        foreach (string map in SecretMaps)
        {
            if (config[map] is not JsonObject values) continue;
            foreach (string key in values.Select(item => item.Key).ToArray())
            {
                if (values[key] is not JsonValue value || !value.TryGetValue(out string? text) || text != KeepSecret) continue;
                if (stored?[map] is JsonObject previous && previous[key] is JsonNode original) values[key] = original.DeepClone();
                else throw new ArgumentException($"Enter a value for {map} '{key}'.");
            }
        }
    }

    private static bool IsHttp(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out Uri? uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

    private static McpServerEntry Entry(string name, string scope, string path, JsonObject config, bool overridden)
    {
        bool enabled = config["enabled"] is not JsonValue flag || !flag.TryGetValue(out bool value) || value;
        string transport = config["url"] is not null ? "http" : "stdio";
        return new McpServerEntry(name, scope, path, config, enabled, transport, overridden);
    }

    private static IEnumerable<(string Name, JsonObject Config)> ReadSection(string path)
    {
        JsonObject? root;
        try
        {
            if (!File.Exists(path)) yield break;
            root = JsonNode.Parse(File.ReadAllText(path), documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }) as JsonObject;
        }
        catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException)
        {
            yield break;
        }
        if (root?[SectionName] is not JsonObject section) yield break;
        foreach ((string name, JsonNode? value) in section)
            if (value is JsonObject config) yield return (name, (JsonObject)config.DeepClone());
    }

    private static string? FindKey(JsonObject section, string name) =>
        section.Select(item => item.Key).FirstOrDefault(key => key.Equals(name, StringComparison.OrdinalIgnoreCase));

    private static async Task<JsonObject> LoadRootAsync(string path, CancellationToken cancellationToken)
    {
        if (!File.Exists(path)) return [];
        string json = await File.ReadAllTextAsync(path, cancellationToken);
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            return JsonNode.Parse(json, documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }) as JsonObject
                ?? throw new InvalidOperationException($"{path} does not contain a JSON object.");
        }
        catch (JsonException exception)
        {
            throw new InvalidOperationException($"{path} is not valid JSON, so it was not changed: {exception.Message}");
        }
    }

    private static async Task WriteRootAsync(string path, JsonObject root, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temporary = path + ".tmp";
        await File.WriteAllTextAsync(temporary, root.ToJsonString(WriteOptions) + Environment.NewLine, cancellationToken);
        File.Move(temporary, path, overwrite: true);
    }
}
