using System.Text.Json;
using System.Text.Json.Nodes;
using StemCode.Application.Abstractions;

namespace StemCode.Infrastructure.Storage;

// These are local user preferences, never repository configuration or an OS security boundary.
internal sealed class ComputerApplicationPolicy(IUserDataPathProvider paths) : IComputerApplicationPolicy
{
    private static readonly object Gate = new();
    private string PolicyPath => Path.Combine(Path.GetDirectoryName(paths.GetConfigurationFilePath())!, "computer-applications.json");

    public string Describe()
    {
        lock (Gate)
        {
            var (restricted, rules) = Read();
            return $"Application allowlist: {(restricted ? "on" : "off")}.\n" +
                (rules.Count == 0 ? "No application rules." : string.Join("\n", rules.Select(rule =>
                    $"{rule.Key}: {(rule.Value ? "allow" : "deny")}")));
        }
    }

    public void Set(string application, bool? allowed)
    {
        string name = Normalize(application);
        Update((restricted, rules) =>
        {
            if (allowed.HasValue) rules[name] = allowed.Value;
            else rules.Remove(name);
            return restricted;
        });
    }

    public void SetRestricted(bool enabled) => Update((_, _) => enabled);

    public void Authorize(string? application)
    {
        lock (Gate)
        {
            var (restricted, rules) = Read();
            // Portals do not disclose a verified application. Never let them bypass an app rule.
            if (string.IsNullOrWhiteSpace(application))
            {
                if (restricted || rules.Values.Any(value => !value))
                    throw new InvalidOperationException("Application restrictions require a verified application identity; unscoped portal or clipboard access is unavailable.");
                return;
            }
            string name = Normalize(application);
            if (rules.TryGetValue(name, out bool allowed) ? !allowed : restricted)
                throw new InvalidOperationException("Computer access to this application is blocked by local application policy.");
        }
    }

    public void AuthorizeBackground(string application)
    {
        lock (Gate)
        {
            var (_, rules) = Read();
            if (!rules.TryGetValue(Normalize(application), out bool allowed) || !allowed)
                throw new InvalidOperationException("Background actions require an explicit local application allow rule.");
        }
    }

    private (bool Restricted, SortedDictionary<string, bool> Rules) Read()
    {
        SortedDictionary<string, bool> rules = new(StringComparer.Ordinal);
        string json;
        try { json = File.ReadAllText(PolicyPath); }
        catch (FileNotFoundException) { return (false, rules); }
        catch (DirectoryNotFoundException) { return (false, rules); }
        using JsonDocument document = JsonDocument.Parse(json);
        JsonElement root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("restricted", out JsonElement mode) ||
            mode.ValueKind is not (JsonValueKind.True or JsonValueKind.False) ||
            !root.TryGetProperty("applications", out JsonElement apps) || apps.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException("Invalid computer application policy.");
        foreach (JsonProperty rule in apps.EnumerateObject())
        {
            if (rule.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False) ||
                !rules.TryAdd(Normalize(rule.Name), rule.Value.GetBoolean()))
                throw new InvalidOperationException("Invalid or duplicate computer application rule.");
        }
        return (mode.GetBoolean(), rules);
    }

    private void Update(Func<bool, SortedDictionary<string, bool>, bool> change)
    {
        lock (Gate)
        {
            string path = PolicyPath;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using FileStream lease = new(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            var (restricted, rules) = Read();
            restricted = change(restricted, rules);
            JsonObject apps = new();
            foreach (var rule in rules) apps[rule.Key] = rule.Value;
            JsonObject root = new() { ["restricted"] = restricted, ["applications"] = apps };
            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temp, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
                File.Move(temp, path, overwrite: true);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }
    }

    private static string Normalize(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 128 || name.Any(char.IsControl))
            throw new ArgumentException("Use an exact application name of 1 to 128 characters.");
        return name.Trim().ToUpperInvariant();
    }
}
