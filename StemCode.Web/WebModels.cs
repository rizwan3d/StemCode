namespace StemCode.Web;

public sealed class WebSettings
{
    public bool OnboardingComplete { get; set; }
    public string Provider { get; set; } = "OpenAi";
    public string Model { get; set; } = "gpt-5";
    public List<string> AvailableModels { get; set; } = ["gpt-5"];
    public string? BaseUrl { get; set; }
    public string ProtectedApiKey { get; set; } = string.Empty;
    public string Profile { get; set; } = "build";
    public string ThinkingMode { get; set; } = "on";
    public string ReasoningEffort { get; set; } = "medium";
    public bool AutoApproveTools { get; set; }
    public bool ProductTelemetry { get; set; }
    public bool ShowReasoning { get; set; } = true;
    public string? CustomInstructions { get; set; }
    public string OpenAiTransport { get; set; } = "ChatCompletions";
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public sealed record PublicSettings(
    bool OnboardingComplete,
    string Provider,
    string Model,
    IReadOnlyList<string> AvailableModels,
    string? BaseUrl,
    bool HasApiKey,
    string Profile,
    string ThinkingMode,
    string ReasoningEffort,
    bool AutoApproveTools,
    bool ProductTelemetry,
    bool ShowReasoning,
    string? CustomInstructions = null,
    string OpenAiTransport = "ChatCompletions");

public sealed record SaveSettingsRequest(
    string Provider,
    string Model,
    string? ApiKey,
    string? BaseUrl,
    string Profile,
    string ThinkingMode,
    string ReasoningEffort,
    bool AutoApproveTools,
    bool ProductTelemetry,
    bool ShowReasoning,
    string? CustomInstructions = null,
    string? OpenAiTransport = null);

/// <summary>Changes only the agent defaults chosen from the composer; omitted values are kept.</summary>
public sealed record UpdateAgentPreferencesRequest(string? Profile, string? ReasoningEffort, string? ThinkingMode = null);

public sealed class WebConversation
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Title { get; set; } = "New task";
    public string Workspace { get; set; } = string.Empty;
    public string Status { get; set; } = "idle";
    public bool Pinned { get; set; }
    public bool Archived { get; set; }
    public Guid? FolderId { get; set; }
    public List<string> Tags { get; set; } = [];
    public string? Instructions { get; set; }
    public string? SessionId { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
    public long NextSequence { get; set; } = 1;
    public List<WebEvent> Events { get; set; } = [];
}

public sealed record ConversationSummary(
    Guid Id,
    string Title,
    string Workspace,
    string Status,
    DateTimeOffset UpdatedAt,
    bool Pinned,
    bool Archived,
    string? Snippet = null,
    Guid? FolderId = null,
    IReadOnlyList<string>? Tags = null);

public sealed class WebEvent
{
    public long Sequence { get; set; }
    public string Type { get; set; } = "status";
    public string? Role { get; set; }
    public string Content { get; set; } = string.Empty;
    public string? Result { get; set; }
    public string? Name { get; set; }
    public string? Data { get; set; }
    public string Status { get; set; } = "complete";
    public int? Rating { get; set; }
    public string? Feedback { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class WebFolder
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "New folder";
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class WebPrompt
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Command { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Content { get; set; } = string.Empty;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public sealed record TagSummary(string Name, int Count);

public sealed record CreateConversationRequest(string Workspace, string? Title);
/// <summary>
/// Partial conversation update. <paramref name="FolderId"/> uses an empty string to
/// remove the conversation from its folder; <paramref name="Instructions"/> uses an
/// empty string to clear per-conversation instructions.
/// </summary>
public sealed record UpdateConversationRequest(
    string? Title,
    bool? Pinned,
    bool? Archived,
    string? FolderId = null,
    IReadOnlyList<string>? Tags = null,
    string? Instructions = null);
public sealed record SaveFolderRequest(string Name);
public sealed record SavePromptRequest(string Command, string Title, string Content);
public sealed record RateEventRequest(int? Rating, string? Feedback);
public sealed record SendMessageRequest(string Content, IReadOnlyList<WebAttachmentRequest>? Attachments = null);
public sealed record WebAttachmentRequest(string Name, string MediaType, string ContentBase64, string? TextContent = null);
public sealed record RunCommandRequest(string Command);
public sealed record ResolveInteractionRequest(string RequestId, string? OptionId, string? Text, bool Cancel = false);
public sealed record SelectModelRequest(string Model);
public sealed record CreateDirectoryRequest(string? Path, string? Name);
public sealed record DirectoryEntry(string Name, string Path, bool IsDirectory);
public sealed record DirectoryListing(string Path, string? Parent, IReadOnlyList<DirectoryEntry> Entries);
public sealed record ProviderOption(string Value, string Label, bool RequiresApiKey, string? DefaultBaseUrl, bool SupportsTransport = false);
