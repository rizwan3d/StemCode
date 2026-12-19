using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;
using StemCode.Application.Models;
using StemCode.Domain.Models;

namespace StemCode.Web;

/// <summary>
/// Persists web settings, folders, prompts, and conversations as JSON under the
/// data directory. Each conversation lives in its own file, so appending an event
/// rewrites one transcript instead of every conversation on the server. Writes are
/// atomic (temporary file, flush to disk, rename), and a file that cannot be parsed
/// is quarantined next to the original instead of being silently overwritten.
/// </summary>
public sealed partial class WebStateStore
{
    private readonly string _settingsPath;
    private readonly string _conversationsDirectory;
    private readonly string _legacyConversationsPath;
    private readonly string _foldersPath;
    private readonly string _promptsPath;
    private readonly IDataProtector _protector;
    private readonly ILogger<WebStateStore> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly JsonSerializerOptions _json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private static readonly JsonSerializerOptions CompactJson = new(JsonSerializerDefaults.Web);
    private WebSettings _settings;
    private readonly Dictionary<Guid, WebConversation> _conversations;
    private readonly List<WebFolder> _folders;
    private readonly List<WebPrompt> _prompts;

    public const int MaxInstructionsLength = 8000;
    public const int MaxTagsPerConversation = 12;
    public const int MaxModelLength = 200;
    public const int MaxApiKeyLength = 4096;

    /// <summary>Event statuses that describe work still in progress.</summary>
    public static readonly IReadOnlySet<string> InFlightEventStatuses =
        new HashSet<string>(["running", "pending", "streaming"], StringComparer.Ordinal);

    /// <summary>Conversation statuses that mean a job is queued or executing.</summary>
    public static readonly IReadOnlySet<string> BusyStatuses =
        new HashSet<string>(["queued", "running", "waiting-input"], StringComparer.Ordinal);

    public WebStateStore(IConfiguration configuration, IDataProtectionProvider dataProtectionProvider, ILogger<WebStateStore>? logger = null)
    {
        _logger = logger ?? NullLogger<WebStateStore>.Instance;
        string dataDirectory = WebPaths.DataDirectory(configuration);
        _settingsPath = Path.Combine(dataDirectory, "settings.json");
        _conversationsDirectory = Path.Combine(dataDirectory, "conversations");
        _legacyConversationsPath = Path.Combine(dataDirectory, "conversations.json");
        _foldersPath = Path.Combine(dataDirectory, "folders.json");
        _promptsPath = Path.Combine(dataDirectory, "prompts.json");
        Directory.CreateDirectory(_conversationsDirectory);
        _protector = dataProtectionProvider.CreateProtector("StemCode.Web.ProviderSecrets.v1");

        _settings = Read<WebSettings>(_settingsPath) ?? new WebSettings();
        _settings.AvailableModels ??= [];
        _folders = Read<List<WebFolder>>(_foldersPath) ?? [];
        _prompts = Read<List<WebPrompt>>(_promptsPath) ?? [];
        _conversations = LoadConversations();

        foreach (WebConversation conversation in _conversations.Values)
        {
            bool changed = false;
            conversation.Tags ??= [];
            conversation.Events ??= [];
            if (conversation.FolderId is { } folderId && _folders.All(folder => folder.Id != folderId))
            {
                conversation.FolderId = null;
                changed = true;
            }

            // Jobs live in this process: anything queued, running, or waiting for
            // input when it stopped cannot continue, and its pending prompts can no
            // longer be answered.
            if (BusyStatuses.Contains(conversation.Status))
            {
                conversation.Status = "interrupted";
                SettleInFlightUnsafe(conversation, "cancelled");
                AppendUnsafe(conversation, "status", null, "The server restarted before this task completed.", status: "error");
                changed = true;
            }
            else if (SettleInFlightUnsafe(conversation, "cancelled"))
            {
                changed = true;
            }

            if (changed) WriteSync(ConversationPath(conversation.Id), conversation);
        }
    }

    // ---- Settings ----------------------------------------------------------

    public async Task<(WebSettings Settings, string ApiKey)> GetSettingsAsync()
    {
        await _gate.WaitAsync();
        try
        {
            return (Clone(_settings), Unprotect(_settings.ProtectedApiKey));
        }
        finally { _gate.Release(); }
    }

    public async Task<PublicSettings> GetPublicSettingsAsync()
    {
        await _gate.WaitAsync();
        try { return ToPublic(_settings); }
        finally { _gate.Release(); }
    }

    // A running task may have been created before another browser changed provider settings.
    // Save only the transport for the same provider, credentials and model.
    public async Task SaveSelectedTransportAsync(WebSettings expected, OpenAiTransport transport)
    {
        if (transport is not (OpenAiTransport.Responses or OpenAiTransport.ChatCompletions)) return;
        await _gate.WaitAsync();
        try
        {
            if (_settings.Provider != expected.Provider || _settings.Model != expected.Model ||
                _settings.BaseUrl != expected.BaseUrl || _settings.ProtectedApiKey != expected.ProtectedApiKey ||
                !string.Equals(_settings.OpenAiTransport, expected.OpenAiTransport, StringComparison.OrdinalIgnoreCase))
                return;

            _settings.OpenAiTransport = transport.ToString();
            _settings.UpdatedAt = DateTimeOffset.UtcNow;
            await WriteAsync(_settingsPath, _settings);
        }
        finally { _gate.Release(); }
    }

    public async Task<PublicSettings> SaveSettingsAsync(SaveSettingsRequest request)
    {
        ValidatedSettings validated = ValidateSettings(request);
        await _gate.WaitAsync();
        try
        {
            bool sameProvider = string.Equals(_settings.Provider, validated.Provider, StringComparison.OrdinalIgnoreCase);
            string protectedKey = sameProvider ? _settings.ProtectedApiKey : string.Empty;
            if (request.ApiKey is not null)
            {
                protectedKey = string.IsNullOrWhiteSpace(request.ApiKey) ? string.Empty : _protector.Protect(request.ApiKey.Trim());
            }

            List<string> availableModels = sameProvider
                ? NormalizeModels((_settings.AvailableModels ?? []).Append(validated.Model))
                : [validated.Model];

            _settings = new WebSettings
            {
                OnboardingComplete = true,
                Provider = validated.Provider,
                Model = validated.Model,
                AvailableModels = availableModels,
                BaseUrl = validated.BaseUrl,
                ProtectedApiKey = protectedKey,
                Profile = validated.Profile,
                ThinkingMode = validated.ThinkingMode,
                ReasoningEffort = validated.ReasoningEffort,
                AutoApproveTools = request.AutoApproveTools,
                ProductTelemetry = request.ProductTelemetry,
                ShowReasoning = request.ShowReasoning,
                CustomInstructions = NormalizeInstructions(request.CustomInstructions),
                OpenAiTransport = validated.OpenAiTransport,
                UpdatedAt = DateTimeOffset.UtcNow
            };
            await WriteAsync(_settingsPath, _settings);
            return ToPublic(_settings);
        }
        finally { _gate.Release(); }
    }

    public async Task<PublicSettings> UpdateAgentPreferencesAsync(UpdateAgentPreferencesRequest request)
    {
        string? profile = request.Profile is null ? null : NormalizeProfile(request.Profile);
        string? reasoning = request.ReasoningEffort is null ? null : NormalizeReasoning(request.ReasoningEffort);
        string? thinking = request.ThinkingMode is null ? null : NormalizeThinking(request.ThinkingMode);
        await _gate.WaitAsync();
        try
        {
            if (!_settings.OnboardingComplete) throw new InvalidOperationException("Complete provider setup first.");
            if (profile is not null) _settings.Profile = profile;
            if (reasoning is not null) _settings.ReasoningEffort = reasoning;
            if (thinking is not null) _settings.ThinkingMode = thinking;
            _settings.UpdatedAt = DateTimeOffset.UtcNow;
            await WriteAsync(_settingsPath, _settings);
            return ToPublic(_settings);
        }
        finally { _gate.Release(); }
    }

    public async Task<PublicSettings> SelectModelAsync(string model)
    {
        await _gate.WaitAsync();
        try
        {
            string normalized = model.Trim();
            if (!_settings.OnboardingComplete)
                throw new InvalidOperationException("Complete provider setup first.");
            if (!_settings.AvailableModels.Contains(normalized, StringComparer.Ordinal))
                throw new ArgumentException("The selected model is not available for the configured provider.");

            _settings.Model = normalized;
            _settings.UpdatedAt = DateTimeOffset.UtcNow;
            await WriteAsync(_settingsPath, _settings);
            return ToPublic(_settings);
        }
        finally { _gate.Release(); }
    }

    public async Task<PublicSettings> UpdateAvailableModelsAsync(string provider, string selectedModel, IEnumerable<string> models)
    {
        await _gate.WaitAsync();
        try
        {
            if (!string.Equals(_settings.Provider, provider, StringComparison.OrdinalIgnoreCase))
                return ToPublic(_settings);

            List<string> availableModels = NormalizeModels(models);
            if (availableModels.Count == 0)
                availableModels = NormalizeModels([selectedModel]);
            if (availableModels.Count == 0)
                throw new InvalidOperationException("The configured provider did not return any models.");

            string preferredModel = selectedModel.Trim();
            string model = availableModels.Contains(preferredModel, StringComparer.Ordinal)
                ? preferredModel
                : availableModels[0];
            if (model == _settings.Model && availableModels.SequenceEqual(_settings.AvailableModels ?? [], StringComparer.Ordinal))
                return ToPublic(_settings);

            _settings.Model = model;
            _settings.AvailableModels = availableModels;
            _settings.UpdatedAt = DateTimeOffset.UtcNow;
            await WriteAsync(_settingsPath, _settings);
            return ToPublic(_settings);
        }
        finally { _gate.Release(); }
    }

    // ---- Conversations -----------------------------------------------------

    public async Task<IReadOnlyList<ConversationSummary>> ListConversationsAsync(string? query = null, bool includeArchived = false)
    {
        await _gate.WaitAsync();
        try
        {
            string[] tokens = (query ?? string.Empty)
                .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            string[] tagFilters = tokens
                .Where(token => token.StartsWith("tag:", StringComparison.OrdinalIgnoreCase) && token.Length > 4)
                .Select(token => token[4..])
                .ToArray();
            string[] terms = tokens
                .Where(token => !token.StartsWith("tag:", StringComparison.OrdinalIgnoreCase))
                .ToArray();

            return _conversations.Values
                .Where(conversation => includeArchived || !conversation.Archived)
                .Where(conversation => tagFilters.All(tag => conversation.Tags.Contains(tag, StringComparer.OrdinalIgnoreCase)))
                .Where(conversation => terms.Length == 0 || terms.All(term => Matches(conversation, term)))
                .OrderByDescending(conversation => conversation.Pinned)
                .ThenByDescending(conversation => conversation.UpdatedAt)
                .Select(conversation => ToSummary(conversation, CreateSnippet(conversation, terms)))
                .ToArray();
        }
        finally { _gate.Release(); }
    }

    public async Task<WebConversation?> GetConversationAsync(Guid id)
    {
        await _gate.WaitAsync();
        try { return _conversations.TryGetValue(id, out WebConversation? conversation) ? Clone(conversation) : null; }
        finally { _gate.Release(); }
    }

    public async Task<bool> ExistsAsync(Guid id)
    {
        await _gate.WaitAsync();
        try { return _conversations.ContainsKey(id); }
        finally { _gate.Release(); }
    }

    /// <summary>Serializes a conversation for a browser stream without an intermediate copy.</summary>
    public async Task<byte[]?> GetConversationJsonAsync(Guid id)
    {
        await _gate.WaitAsync();
        try
        {
            return _conversations.TryGetValue(id, out WebConversation? conversation)
                ? JsonSerializer.SerializeToUtf8Bytes(conversation, CompactJson)
                : null;
        }
        finally { _gate.Release(); }
    }

    public async Task<WebConversation> CreateConversationAsync(string workspace, string? title)
    {
        string trimmedTitle = title?.Trim() ?? string.Empty;
        WebConversation conversation = new()
        {
            Workspace = workspace,
            Title = TrimTitle(trimmedTitle.Length == 0 ? WorkspaceName(workspace) : trimmedTitle)
        };

        await _gate.WaitAsync();
        try
        {
            _conversations.Add(conversation.Id, conversation);
            await PersistConversationAsync(conversation);
            return Clone(conversation);
        }
        finally { _gate.Release(); }
    }

    public async Task<WebEvent> AppendEventAsync(Guid id, string type, string? role, string content, string? name = null, string? data = null, string status = "complete")
    {
        await _gate.WaitAsync();
        try
        {
            WebConversation conversation = GetRequired(id);
            WebEvent item = AppendUnsafe(conversation, type, role, content, name, data, status);
            await PersistConversationAsync(conversation);
            return Clone(item);
        }
        finally { _gate.Release(); }
    }

    public async Task UpdateEventAsync(Guid id, long sequence, Func<WebEvent, WebEvent> update, bool persist = true)
    {
        await _gate.WaitAsync();
        try
        {
            WebConversation conversation = GetRequired(id);
            int index = conversation.Events.FindIndex(item => item.Sequence == sequence);
            if (index >= 0) conversation.Events[index] = update(conversation.Events[index]);
            conversation.UpdatedAt = DateTimeOffset.UtcNow;
            if (persist) await PersistConversationAsync(conversation);
        }
        finally { _gate.Release(); }
    }

    /// <summary>
    /// Marks events that were still running, streaming, or awaiting input with
    /// <paramref name="status"/>. Used after a job stops so nothing stays spinning.
    /// Returns false when the conversation no longer exists.
    /// </summary>
    public async Task<bool> SettleInFlightEventsAsync(Guid id, string status)
    {
        await _gate.WaitAsync();
        try
        {
            if (!_conversations.TryGetValue(id, out WebConversation? conversation)) return false;
            if (SettleInFlightUnsafe(conversation, status)) await PersistConversationAsync(conversation);
            return true;
        }
        finally { _gate.Release(); }
    }

    public async Task SetStatusAsync(Guid id, string status, string? sessionId = null)
    {
        await _gate.WaitAsync();
        try
        {
            WebConversation conversation = GetRequired(id);
            conversation.Status = status;
            conversation.SessionId = sessionId ?? conversation.SessionId;
            conversation.UpdatedAt = DateTimeOffset.UtcNow;
            await PersistConversationAsync(conversation);
        }
        finally { _gate.Release(); }
    }

    /// <summary>Forgets the agent session so the next prompt starts a new one.</summary>
    public async Task ClearSessionAsync(Guid id)
    {
        await _gate.WaitAsync();
        try
        {
            if (!_conversations.TryGetValue(id, out WebConversation? conversation) || conversation.SessionId is null) return;
            conversation.SessionId = null;
            await PersistConversationAsync(conversation);
        }
        finally { _gate.Release(); }
    }

    public async Task<bool> DeleteConversationAsync(Guid id)
    {
        await _gate.WaitAsync();
        try
        {
            if (!_conversations.Remove(id)) return false;
            string path = ConversationPath(id);
            if (File.Exists(path)) File.Delete(path);
            return true;
        }
        finally { _gate.Release(); }
    }

    public async Task<WebConversation> UpdateConversationAsync(Guid id, UpdateConversationRequest request)
    {
        await _gate.WaitAsync();
        try
        {
            WebConversation conversation = GetRequired(id);
            if (request.Title is not null) conversation.Title = TrimTitle(request.Title.Trim());
            if (request.Pinned is not null) conversation.Pinned = request.Pinned.Value;
            if (request.Archived is not null)
            {
                conversation.Archived = request.Archived.Value;
                if (conversation.Archived) conversation.Pinned = false;
            }
            if (request.FolderId is not null)
            {
                if (request.FolderId.Length == 0) conversation.FolderId = null;
                else if (Guid.TryParse(request.FolderId, out Guid folderId) && _folders.Any(folder => folder.Id == folderId))
                    conversation.FolderId = folderId;
                else throw new ArgumentException("That folder does not exist.");
            }
            if (request.Tags is not null) conversation.Tags = NormalizeTags(request.Tags);
            if (request.Instructions is not null) conversation.Instructions = NormalizeInstructions(request.Instructions);
            conversation.UpdatedAt = DateTimeOffset.UtcNow;
            await PersistConversationAsync(conversation);
            return Clone(conversation);
        }
        finally { _gate.Release(); }
    }

    public async Task<WebEvent> RateEventAsync(Guid id, long sequence, RateEventRequest request)
    {
        if (request.Rating is not null and not (-1 or 1))
            throw new ArgumentException("Rating must be 1, -1, or null.");
        await _gate.WaitAsync();
        try
        {
            WebConversation conversation = GetRequired(id);
            WebEvent item = conversation.Events.FirstOrDefault(candidate => candidate.Sequence == sequence)
                ?? throw new KeyNotFoundException($"Event {sequence} was not found.");
            if (item.Type != "message" || item.Role != "assistant")
                throw new ArgumentException("Only assistant responses can be rated.");
            item.Rating = request.Rating;
            string? feedback = request.Feedback?.Trim();
            item.Feedback = string.IsNullOrEmpty(feedback) ? null : feedback[..Math.Min(feedback.Length, 2000)];
            await PersistConversationAsync(conversation);
            return Clone(item);
        }
        finally { _gate.Release(); }
    }

    /// <summary>Returns the most recent plain-text prompt (not a slash command) sent to the agent.</summary>
    public async Task<string?> GetLastUserPromptAsync(Guid id)
    {
        await _gate.WaitAsync();
        try
        {
            return GetRequired(id).Events
                .LastOrDefault(item => item is { Type: "message", Role: "user" } && item.Name != "command")
                ?.Content;
        }
        finally { _gate.Release(); }
    }

    /// <summary>
    /// Copies a transcript into a new idle conversation. The agent session is not
    /// copied: the clone starts a fresh provider session on its next prompt.
    /// </summary>
    public async Task<WebConversation> ImportConversationAsync(WebConversation source, string workspace, string? titleSuffix = null)
    {
        if ((source.Events?.Count ?? 0) > 50_000) throw new ArgumentException("The conversation has too many events to import.");
        WebConversation conversation = new()
        {
            Title = TrimTitle((string.IsNullOrWhiteSpace(source.Title) ? WorkspaceName(workspace) : source.Title.Trim()) + (titleSuffix ?? string.Empty)),
            Workspace = workspace,
            Tags = NormalizeTags(source.Tags ?? []),
            Instructions = NormalizeInstructions(source.Instructions)
        };
        foreach (WebEvent item in (source.Events ?? []).Where(item => item is not null).OrderBy(item => item.Sequence))
        {
            WebEvent copy = AppendUnsafe(conversation, item.Type ?? "status", item.Role, item.Content ?? string.Empty, item.Name, item.Data,
                InFlightEventStatuses.Contains(item.Status ?? string.Empty) ? "cancelled" : item.Status ?? "complete");
            copy.Result = item.Result;
            copy.Rating = item.Rating is -1 or 1 ? item.Rating : null;
            copy.Feedback = item.Feedback;
            copy.CreatedAt = item.CreatedAt;
        }
        conversation.UpdatedAt = DateTimeOffset.UtcNow;

        await _gate.WaitAsync();
        try
        {
            if (source.FolderId is { } folderId && _folders.Any(folder => folder.Id == folderId))
                conversation.FolderId = folderId;
            _conversations.Add(conversation.Id, conversation);
            await PersistConversationAsync(conversation);
            return Clone(conversation);
        }
        finally { _gate.Release(); }
    }

    // ---- Tags, folders, prompts -------------------------------------------

    public async Task<IReadOnlyList<TagSummary>> ListTagsAsync()
    {
        await _gate.WaitAsync();
        try
        {
            return _conversations.Values
                .Where(conversation => !conversation.Archived)
                .SelectMany(conversation => conversation.Tags)
                .GroupBy(tag => tag, StringComparer.OrdinalIgnoreCase)
                .Select(group => new TagSummary(group.First(), group.Count()))
                .OrderBy(tag => tag.Name, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
        finally { _gate.Release(); }
    }

    public async Task<IReadOnlyList<WebFolder>> ListFoldersAsync()
    {
        await _gate.WaitAsync();
        try { return Clone(_folders.OrderBy(folder => folder.Name, StringComparer.OrdinalIgnoreCase).ToList()); }
        finally { _gate.Release(); }
    }

    public async Task<WebFolder> CreateFolderAsync(string name)
    {
        WebFolder folder = new() { Name = NormalizeFolderName(name) };
        await _gate.WaitAsync();
        try
        {
            if (_folders.Count >= 200) throw new ArgumentException("You can create at most 200 folders.");
            _folders.Add(folder);
            await WriteAsync(_foldersPath, _folders);
            return Clone(folder);
        }
        finally { _gate.Release(); }
    }

    public async Task<WebFolder> RenameFolderAsync(Guid id, string name)
    {
        string normalized = NormalizeFolderName(name);
        await _gate.WaitAsync();
        try
        {
            WebFolder folder = _folders.FirstOrDefault(item => item.Id == id)
                ?? throw new KeyNotFoundException($"Folder {id} was not found.");
            folder.Name = normalized;
            await WriteAsync(_foldersPath, _folders);
            return Clone(folder);
        }
        finally { _gate.Release(); }
    }

    /// <summary>Deletes a folder. Its conversations are kept and moved out of the folder.</summary>
    public async Task<bool> DeleteFolderAsync(Guid id)
    {
        await _gate.WaitAsync();
        try
        {
            if (_folders.RemoveAll(item => item.Id == id) == 0) return false;
            await WriteAsync(_foldersPath, _folders);
            foreach (WebConversation conversation in _conversations.Values.Where(item => item.FolderId == id))
            {
                conversation.FolderId = null;
                await PersistConversationAsync(conversation);
            }
            return true;
        }
        finally { _gate.Release(); }
    }

    public async Task<IReadOnlyList<WebPrompt>> ListPromptsAsync()
    {
        await _gate.WaitAsync();
        try { return Clone(_prompts.OrderBy(prompt => prompt.Command, StringComparer.OrdinalIgnoreCase).ToList()); }
        finally { _gate.Release(); }
    }

    public async Task<WebPrompt> SavePromptAsync(Guid? id, SavePromptRequest request)
    {
        string command = NormalizePromptCommand(request.Command);
        string title = string.IsNullOrWhiteSpace(request.Title) ? command : request.Title.Trim();
        if (title.Length > 100) throw new ArgumentException("Prompt titles may not exceed 100 characters.");
        if (string.IsNullOrWhiteSpace(request.Content)) throw new ArgumentException("Prompt content is required.");
        if (request.Content.Length > 20000) throw new ArgumentException("Prompt content may not exceed 20,000 characters.");

        await _gate.WaitAsync();
        try
        {
            if (_prompts.Any(prompt => prompt.Id != id && string.Equals(prompt.Command, command, StringComparison.OrdinalIgnoreCase)))
                throw new ArgumentException($"A prompt named '{command}' already exists.");
            WebPrompt prompt;
            if (id is { } existingId)
            {
                prompt = _prompts.FirstOrDefault(item => item.Id == existingId)
                    ?? throw new KeyNotFoundException($"Prompt {existingId} was not found.");
            }
            else
            {
                if (_prompts.Count >= 500) throw new ArgumentException("You can save at most 500 prompts.");
                prompt = new WebPrompt();
                _prompts.Add(prompt);
            }
            prompt.Command = command;
            prompt.Title = title;
            prompt.Content = request.Content;
            prompt.UpdatedAt = DateTimeOffset.UtcNow;
            await WriteAsync(_promptsPath, _prompts);
            return Clone(prompt);
        }
        finally { _gate.Release(); }
    }

    public async Task<bool> DeletePromptAsync(Guid id)
    {
        await _gate.WaitAsync();
        try
        {
            if (_prompts.RemoveAll(item => item.Id == id) == 0) return false;
            await WriteAsync(_promptsPath, _prompts);
            return true;
        }
        finally { _gate.Release(); }
    }

    // ---- Validation --------------------------------------------------------

    private sealed record ValidatedSettings(string Provider, string Model, string? BaseUrl, string Profile, string ThinkingMode, string ReasoningEffort, string OpenAiTransport);

    private static ValidatedSettings ValidateSettings(SaveSettingsRequest request)
    {
        if (!Enum.TryParse(request.Provider?.Trim(), true, out ProviderKind provider) || !Enum.IsDefined(provider))
            throw new ArgumentException("Unsupported provider.");
        string model = request.Model?.Trim() ?? string.Empty;
        if (model.Length is 0 or > MaxModelLength) throw new ArgumentException("Enter a model id of at most 200 characters.");
        if (request.ApiKey?.Length > MaxApiKeyLength) throw new ArgumentException("The API key is too long.");

        string? baseUrl = string.IsNullOrWhiteSpace(request.BaseUrl) ? null : request.BaseUrl.Trim();
        if (baseUrl is not null &&
            (!Uri.TryCreate(baseUrl, UriKind.Absolute, out Uri? uri) || uri.Scheme is not ("http" or "https") || baseUrl.Length > 2048))
            throw new ArgumentException("The base URL must be an absolute http:// or https:// URL.");
        if (baseUrl is null && provider == ProviderKind.OpenAiCompatible)
            throw new ArgumentException("An OpenAI-compatible provider requires a base URL.");

        string transport = string.IsNullOrWhiteSpace(request.OpenAiTransport) ? nameof(OpenAiTransport.ChatCompletions) : request.OpenAiTransport.Trim();
        if (!Enum.TryParse(transport, true, out OpenAiTransport parsedTransport) || !Enum.IsDefined(parsedTransport))
            throw new ArgumentException("The OpenAI transport must be Auto, Responses, or ChatCompletions.");

        return new ValidatedSettings(
            provider.ToString(),
            model,
            baseUrl,
            NormalizeProfile(request.Profile),
            NormalizeThinking(request.ThinkingMode),
            NormalizeReasoning(request.ReasoningEffort),
            parsedTransport.ToString());
    }

    internal static string NormalizeProfile(string? profile)
    {
        string trimmed = profile?.Trim() ?? string.Empty;
        if (!ProfileName().IsMatch(trimmed))
            throw new ArgumentException("Profile names use 1–64 letters, digits, dots, hyphens, or underscores.");
        return trimmed;
    }

    private static string NormalizeThinking(string? value) =>
        ThinkingModeOptions.NormalizeOrThrow(value) ?? ThinkingModeOptions.On;

    private static string NormalizeReasoning(string? value) =>
        ReasoningEffortOptions.NormalizeOrThrow(value) ?? ReasoningEffortOptions.Medium;

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9_.-]{0,63}$")]
    private static partial Regex ProfileName();

    // ---- Internals ---------------------------------------------------------

    private WebConversation GetRequired(Guid id) => _conversations.TryGetValue(id, out WebConversation? value)
        ? value
        : throw new KeyNotFoundException($"Conversation {id} was not found.");

    private static WebEvent AppendUnsafe(WebConversation conversation, string type, string? role, string content, string? name = null, string? data = null, string status = "complete")
    {
        WebEvent item = new()
        {
            Sequence = conversation.NextSequence++, Type = type, Role = role, Content = content,
            Name = name, Data = data, Status = status
        };
        conversation.Events.Add(item);
        conversation.UpdatedAt = DateTimeOffset.UtcNow;
        return item;
    }

    private static bool SettleInFlightUnsafe(WebConversation conversation, string status)
    {
        bool changed = false;
        foreach (WebEvent item in conversation.Events.Where(item => InFlightEventStatuses.Contains(item.Status)))
        {
            // A streamed answer that was cut off keeps its text; the rest is marked as stopped.
            item.Status = item.Type == "message" ? "complete" : status;
            if (item.Type == "interaction") item.Result ??= "Cancelled";
            changed = true;
        }
        return changed;
    }

    private string ConversationPath(Guid id) => Path.Combine(_conversationsDirectory, id.ToString("N") + ".json");

    private Dictionary<Guid, WebConversation> LoadConversations()
    {
        Dictionary<Guid, WebConversation> conversations = new();
        foreach (string path in Directory.EnumerateFiles(_conversationsDirectory, "*.json"))
        {
            WebConversation? conversation = Read<WebConversation>(path);
            if (conversation is null || conversation.Id == Guid.Empty) continue;
            conversation.Events ??= [];
            conversations[conversation.Id] = conversation;
        }

        // Earlier versions kept every conversation in one file; split it once.
        if (File.Exists(_legacyConversationsPath))
        {
            List<WebConversation>? legacy = Read<List<WebConversation>>(_legacyConversationsPath);
            if (legacy is not null)
            {
                foreach (WebConversation conversation in legacy.Where(item => item is not null && item.Id != Guid.Empty))
                {
                    if (conversations.ContainsKey(conversation.Id)) continue;
                    conversation.Events ??= [];
                    conversations[conversation.Id] = conversation;
                    WriteSync(ConversationPath(conversation.Id), conversation);
                }
                File.Move(_legacyConversationsPath, _legacyConversationsPath + ".migrated", overwrite: true);
                _logger.LogInformation("Migrated {Count} conversations to per-conversation files.", legacy.Count);
            }
        }

        return conversations;
    }

    private Task PersistConversationAsync(WebConversation conversation) => WriteAsync(ConversationPath(conversation.Id), conversation);

    private async Task WriteAsync<T>(string path, T value)
    {
        string temporary = path + ".tmp";
        await using (FileStream stream = new(temporary, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.Asynchronous))
        {
            await JsonSerializer.SerializeAsync(stream, value, _json);
            await stream.FlushAsync();
            stream.Flush(flushToDisk: true);
        }
        File.Move(temporary, path, true);
    }

    private void WriteSync<T>(string path, T value)
    {
        string temporary = path + ".tmp";
        using (FileStream stream = new(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(stream, value, _json);
            stream.Flush(flushToDisk: true);
        }
        File.Move(temporary, path, true);
    }

    private T? Read<T>(string path)
    {
        if (!File.Exists(path)) return default;
        try
        {
            using FileStream stream = File.OpenRead(path);
            return JsonSerializer.Deserialize<T>(stream, _json);
        }
        catch (JsonException exception)
        {
            // Never overwrite a file we could not read: keep it for recovery.
            string quarantine = $"{path}.corrupt-{DateTimeOffset.UtcNow:yyyyMMddHHmmss}";
            try { File.Move(path, quarantine, overwrite: true); }
            catch (IOException) { }
            _logger.LogError(exception, "Could not parse {Path}; moved it to {Quarantine} and started without it.", path, quarantine);
            return default;
        }
    }

    private string Unprotect(string protectedValue)
    {
        if (string.IsNullOrWhiteSpace(protectedValue)) return string.Empty;
        try { return _protector.Unprotect(protectedValue); }
        catch (Exception exception)
        {
            _logger.LogWarning(exception,
                "The saved provider API key could not be decrypted. The Data Protection keys changed or were lost; enter the key again in Settings.");
            return string.Empty;
        }
    }

    private static PublicSettings ToPublic(WebSettings settings) => new(
        settings.OnboardingComplete, settings.Provider, settings.Model,
        NormalizeModels((settings.AvailableModels ?? []).Append(settings.Model)), settings.BaseUrl,
        !string.IsNullOrWhiteSpace(settings.ProtectedApiKey), settings.Profile, settings.ThinkingMode,
        settings.ReasoningEffort, settings.AutoApproveTools, settings.ProductTelemetry, settings.ShowReasoning,
        settings.CustomInstructions, settings.OpenAiTransport ?? nameof(OpenAiTransport.ChatCompletions));

    private static ConversationSummary ToSummary(WebConversation conversation, string? snippet = null) => new(
        conversation.Id, conversation.Title, conversation.Workspace, conversation.Status, conversation.UpdatedAt,
        conversation.Pinned, conversation.Archived, snippet, conversation.FolderId, conversation.Tags);

    private static bool Matches(WebConversation conversation, string term) =>
        Contains(conversation.Title, term) || Contains(conversation.Workspace, term) ||
        conversation.Tags.Any(tag => Contains(tag, term)) ||
        conversation.Events.Any(item => Contains(item.Content, term) || Contains(item.Result, term) || Contains(item.Name, term));

    private static bool Contains(string? value, string term) =>
        value is not null && value.Contains(term, StringComparison.OrdinalIgnoreCase);

    private static string? CreateSnippet(WebConversation conversation, IReadOnlyList<string> terms)
    {
        if (terms.Count == 0) return null;
        string? content = conversation.Events
            .SelectMany(item => new[] { item.Content, item.Result })
            .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value) && terms.Any(term => value.Contains(term, StringComparison.OrdinalIgnoreCase)));
        if (content is null) return null;
        string normalized = string.Join(' ', content.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        int match = terms.Select(term => normalized.IndexOf(term, StringComparison.OrdinalIgnoreCase)).Where(index => index >= 0).DefaultIfEmpty(0).Min();
        int start = Math.Max(0, match - 55);
        int length = Math.Min(150, normalized.Length - start);
        return (start > 0 ? "…" : string.Empty) + normalized.Substring(start, length) + (start + length < normalized.Length ? "…" : string.Empty);
    }

    private static string WorkspaceName(string workspace)
    {
        string name = new DirectoryInfo(Path.TrimEndingDirectorySeparator(workspace)).Name;
        return string.IsNullOrWhiteSpace(name) ? workspace : name;
    }

    private static string TrimTitle(string title) => title.Length <= 100 ? title : title[..100].TrimEnd();

    private static string? NormalizeInstructions(string? value)
    {
        string? trimmed = value?.Trim();
        if (string.IsNullOrEmpty(trimmed)) return null;
        if (trimmed.Length > MaxInstructionsLength)
            throw new ArgumentException($"Instructions may not exceed {MaxInstructionsLength:N0} characters.");
        return trimmed;
    }

    internal static List<string> NormalizeTags(IEnumerable<string> tags)
    {
        List<string> normalized = tags
            .Where(tag => !string.IsNullOrWhiteSpace(tag))
            .Select(tag => string.Join('-', tag.Trim().TrimStart('#').Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToLowerInvariant())
            .Where(tag => tag.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (normalized.Any(tag => tag.Length > 32)) throw new ArgumentException("Tags may not exceed 32 characters.");
        if (normalized.Count > MaxTagsPerConversation) throw new ArgumentException($"A conversation may have at most {MaxTagsPerConversation} tags.");
        return normalized;
    }

    private static string NormalizeFolderName(string? name)
    {
        string trimmed = name?.Trim() ?? string.Empty;
        if (trimmed.Length == 0) throw new ArgumentException("Folder name is required.");
        if (trimmed.Length > 60) throw new ArgumentException("Folder names may not exceed 60 characters.");
        return trimmed;
    }

    private static string NormalizePromptCommand(string? command)
    {
        string trimmed = (command ?? string.Empty).Trim().TrimStart('/');
        if (trimmed.Length is 0 or > 40 || !trimmed.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_'))
            throw new ArgumentException("Prompt commands use 1–40 letters, digits, hyphens, or underscores.");
        return trimmed.ToLowerInvariant();
    }

    private static List<string> NormalizeModels(IEnumerable<string>? models) => (models ?? [])
        .Where(model => !string.IsNullOrWhiteSpace(model))
        .Select(model => model.Trim())
        .Where(model => model.Length <= MaxModelLength)
        .Distinct(StringComparer.Ordinal)
        .OrderBy(model => model, StringComparer.OrdinalIgnoreCase)
        .ToList();

    private T Clone<T>(T value) => JsonSerializer.Deserialize<T>(JsonSerializer.SerializeToUtf8Bytes(value, CompactJson), CompactJson)!;
}
