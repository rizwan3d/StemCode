using StemCode.Application.Commands;
using StemCode.Application.Models;
using StemCode.Domain.Models;

namespace StemCode.Web;

/// <summary>Builds StemCode provider profiles from the web settings.</summary>
public static class WebProviders
{
    public static AgentProviderProfile CreateProfile(WebSettings settings)
    {
        if (!Enum.TryParse(settings.Provider, true, out ProviderKind provider))
            throw new InvalidOperationException($"Unknown provider '{settings.Provider}'.");
        string? baseUrl = string.IsNullOrWhiteSpace(settings.BaseUrl) ? provider.GetManagedBaseUrl() : settings.BaseUrl;
        OpenAiTransport transport = SupportsTransport(provider) &&
                                    Enum.TryParse(settings.OpenAiTransport, true, out OpenAiTransport parsed)
            ? parsed
            : OpenAiTransport.ChatCompletions;
        return new AgentProviderProfile(provider, baseUrl, transport);
    }

    public static bool RequiresApiKey(ProviderKind provider) => provider is not (ProviderKind.Ollama or ProviderKind.LmStudio);

    /// <summary>Providers that can use either the Chat Completions or the Responses API.</summary>
    public static bool SupportsTransport(ProviderKind provider) => provider is ProviderKind.OpenAi or ProviderKind.OpenAiCompatible;

    public static IReadOnlyList<ProviderOption> Options() => Enum.GetValues<ProviderKind>()
        .Select(kind => new ProviderOption(kind.ToString(), kind.ToDisplayName(), RequiresApiKey(kind), kind.GetManagedBaseUrl(), SupportsTransport(kind)))
        .ToArray();
}

/// <summary>
/// Slash commands that make sense only in a local terminal. The web host keeps
/// provider configuration in its own settings and offers its own export.
/// </summary>
public static class WebCommandPolicy
{
    private static readonly Dictionary<string, string> Unsupported = new(StringComparer.OrdinalIgnoreCase)
    {
        ["exit"] = "There is no shell to exit in StemCode Web. Close the tab; the server keeps running.",
        ["a"] = "Use /agent.",
        ["copy"] = "Use the Copy button under a response instead.",
        ["update"] = "Update the server by deploying a new StemCode Web image or build.",
        ["setup-sandbox"] = "Run /setup-sandbox from the StemCode CLI on the server.",
        ["onboard"] = "Configure providers in Settings → Provider.",
        ["provider"] = "Switch providers in Settings → Provider.",
        ["export"] = "Use the Export button in the top bar; /export writes files on the server."
    };

    public static IReadOnlyList<ReplCommandMetadata> Commands { get; } = ReplCommandCatalog.All
        .Where(command => !Unsupported.ContainsKey(command.CommandName))
        .ToArray();

    private static readonly HashSet<string> BuiltInNames = new(ReplCommandCatalog.All.Select(command => command.CommandName), StringComparer.OrdinalIgnoreCase);

    /// <summary>Groups for the command browser. Anything unlisted is "Session".</summary>
    private static readonly Dictionary<string, string> Categories = new(StringComparer.OrdinalIgnoreCase)
    {
        ["autocommit"] = "Git", ["worktree"] = "Git", ["undo"] = "Git", ["redo"] = "Git", ["rewind"] = "Git", ["share"] = "Git",
        ["mcp"] = "MCP & tools", ["lsp"] = "MCP & tools", ["index"] = "MCP & tools", ["skill"] = "MCP & tools", ["terminals"] = "MCP & tools", ["tooloutput"] = "MCP & tools", ["reload"] = "MCP & tools",
        ["models"] = "Model & agent", ["use"] = "Model & agent", ["profile"] = "Model & agent", ["agent"] = "Model & agent", ["reasoning"] = "Model & agent", ["thinking"] = "Model & agent", ["output-style"] = "Model & agent", ["lessons"] = "Model & agent",
        ["allow"] = "Permissions", ["deny"] = "Permissions", ["permissions"] = "Permissions", ["rules"] = "Permissions", ["redact"] = "Permissions",
        ["config"] = "Diagnostics", ["doctor"] = "Diagnostics", ["version"] = "Diagnostics", ["budget"] = "Diagnostics", ["setting"] = "Diagnostics", ["disableanalytics"] = "Diagnostics", ["init"] = "Diagnostics"
    };

    public static string Category(string commandName) => Categories.GetValueOrDefault(commandName, "Session");

    /// <summary>
    /// Workspace custom commands (<c>.stemcode/commands</c>) and MCP prompts
    /// (<c>/mcp__server__prompt</c>) are expanded by the agent turn, not by the
    /// command runner, so they must be sent as prompts.
    /// </summary>
    public static bool RunsAsPrompt(string commandText, string? workspace)
    {
        string name = CommandName(commandText);
        if (name.Length == 0 || BuiltInNames.Contains(name)) return false;
        if (name.StartsWith("mcp__", StringComparison.OrdinalIgnoreCase)) return true;
        if (string.IsNullOrWhiteSpace(workspace)) return false;
        try
        {
            return CustomSlashCommandService.List(workspace)
                .Any(command => command.Command.TrimStart('/').Equals(name, StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { return false; }
    }

    private static string CommandName(string commandText) =>
        commandText.TrimStart().TrimStart('/').Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? string.Empty;

    /// <summary>Returns a user-facing reason when the command cannot run here.</summary>
    public static string? Reject(string commandText)
    {
        string name = CommandName(commandText);
        return Unsupported.TryGetValue(name, out string? reason) ? $"/{name} is not available in StemCode Web. {reason}" : null;
    }
}
