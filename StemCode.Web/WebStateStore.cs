using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;

namespace StemCode.Web;

public sealed class WebStateStore
{
    private readonly string _settingsPath;
    private readonly string _conversationsPath;
    private readonly string _foldersPath;
    private readonly string _promptsPath;
    private readonly IDataProtector _protector;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly JsonSerializerOptions _json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private WebSettings _settings;
    private readonly Dictionary<Guid, WebConversation> _conversations;
    private readonly List<WebFolder> _folders;
    private readonly List<WebPrompt> _prompts;

    public const int MaxInstructionsLength = 8000;
    public const int MaxTagsPerConversation = 12;

    public WebStateStore(IConfiguration configuration, IDataProtectionProvider dataProtectionProvider)
    {
        string dataDirectory = WebPaths.DataDirectory(configuration);
        _settingsPath = Path.Combine(dataDirectory, "settings.json");
        _conversationsPath = Path.Combine(dataDirectory, "conversations.json");
        _foldersPath = Path.Combine(dataDirectory, "folders.json");
        _promptsPath = Path.Combine(dataDirectory, "prompts.json");
        _protector = dataProtectionProvider.CreateProtector("StemCode.Web.ProviderSecrets.v1");
        _settings = Read<WebSettings>(_settingsPath) ?? new WebSettings();
        _conversations = (Read<List<WebConversation>>(_conversationsPath) ?? [])
            .ToDictionary(conversation => conversation.Id);
        _folders = Read<List<WebFolder>>(_foldersPath) ?? [];
        _prompts = Read<List<WebPrompt>>(_promptsPath) ?? [];
        foreach (WebConversation conversation in _conversations.Values)
        {
            conversation.Tags ??= [];
            if (conversation.FolderId is { } folderId && _folders.All(folder => folder.Id != folderId))
                conversation.FolderId = null;
        }

        foreach (WebConversation conversation in _conversations.Values.Where(item => item.Status is "queued" or "running"))
        {
            conversation.Status = "interrupted";
            AppendUnsafe(conversation, "status", null, "The server restarted before this task completed.", status: "error");
        }
    }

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

    public async Task<PublicSettings> SaveSettingsAsync(SaveSettingsRequest request)
    {
        await _gate.WaitAsync();
        try
        {
            bool sameProvider = string.Equals(
                _settings.Provider,
                request.Provider.Trim(),
                StringComparison.OrdinalIgnoreCase);
            string protectedKey = sameProvider ? _settings.ProtectedApiKey : string.Empty;
            if (request.ApiKey is not null)
            {
                protectedKey = string.IsNullOrWhiteSpace(request.ApiKey) ? string.Empty : _protector.Protect(request.ApiKey.Trim());
            }

            string provider = request.Provider.Trim();
            string model = request.Model.Trim();
            List<string> availableModels = sameProvider
                ? NormalizeModels((_settings.AvailableModels ?? []).Append(model))
                : [model];

            _settings = new WebSettings
            {
                OnboardingComplete = true,
                Provider = provider,
                Model = model,
                AvailableModels = availableModels,
                BaseUrl = string.IsNullOrWhiteSpace(request.BaseUrl) ? null : request.BaseUrl.Trim(),
                ProtectedApiKey = protectedKey,
                Profile = request.Profile.Trim(),
                ThinkingMode = request.ThinkingMode.Trim(),
                ReasoningEffort = request.ReasoningEffort.Trim(),
                AutoApproveTools = request.AutoApproveTools,
                ProductTelemetry = request.ProductTelemetry,
                ShowReasoning = request.ShowReasoning,
                CustomInstructions = NormalizeInstructions(request.CustomInstructions),
                UpdatedAt = DateTimeOffset.UtcNow
            };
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
            _settings.Model = availableModels.Contains(preferredModel, StringComparer.Ordinal)
                ? preferredModel
                : availableModels[0];
            _settings.AvailableModels = availableModels;
            _settings.UpdatedAt = DateTimeOffset.UtcNow;
            await WriteAsync(_settingsPath, _settings);
            return ToPublic(_settings);
        }
        finally { _gate.Release(); }
    }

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
                .Select(conversation => new { Conversation = conversation, Search = SearchText(conversation) })
                .Where(item => terms.Length == 0 || terms.All(term => item.Search.Contains(term, StringComparison.OrdinalIgnoreCase)))
                .OrderByDescending(item => item.Conversation.Pinned)
                .ThenByDescending(item => item.Conversation.UpdatedAt)
                .Select(item => ToSummary(item.Conversation, CreateSnippet(item.Conversation, terms)))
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

    public async Task<WebConversation> CreateConversationAsync(string workspace, string? title)
    {
        WebConversation conversation = new()
        {
            Workspace = workspace,
            Title = string.IsNullOrWhiteSpace(title) ? new DirectoryInfo(workspace).Name : title.Trim()
        };

        await _gate.WaitAsync();
        try
        {
            _conversations.Add(conversation.Id, conversation);
            await PersistConversationsAsync();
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
            await PersistConversationsAsync();
            return item;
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
            if (persist) await PersistConversationsAsync();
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
            await PersistConversationsAsync();
        }
        finally { _gate.Release(); }
    }

    public async Task DeleteConversationAsync(Guid id)
    {
        await _gate.WaitAsync();
        try
        {
            _conversations.Remove(id);
            await PersistConversationsAsync();
        }
        finally { _gate.Release(); }
    }

    public async Task<WebConversation> UpdateConversationAsync(Guid id, UpdateConversationRequest request)
    {
        await _gate.WaitAsync();
        try
        {
            WebConversation conversation = GetRequired(id);
            if (request.Title is not null) conversation.Title = request.Title.Trim();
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
            await PersistConversationsAsync();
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
            await PersistConversationsAsync();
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
        WebConversation conversation = new()
        {
            Title = TrimTitle((string.IsNullOrWhiteSpace(source.Title) ? new DirectoryInfo(workspace).Name : source.Title.Trim()) + (titleSuffix ?? string.Empty)),
            Workspace = workspace,
            Tags = NormalizeTags(source.Tags ?? []),
            Instructions = NormalizeInstructions(source.Instructions)
        };
        foreach (WebEvent item in (source.Events ?? []).OrderBy(item => item.Sequence))
        {
            WebEvent copy = AppendUnsafe(conversation, item.Type, item.Role, item.Content ?? string.Empty, item.Name, item.Data,
                item.Status is "running" or "pending" or "streaming" ? "cancelled" : item.Status ?? "complete");
            copy.Result = item.Result;
            copy.Rating = item.Rating;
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
            await PersistConversationsAsync();
            return Clone(conversation);
        }
        finally { _gate.Release(); }
    }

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
            bool moved = false;
            foreach (WebConversation conversation in _conversations.Values.Where(item => item.FolderId == id))
            {
                conversation.FolderId = null;
                moved = true;
            }
            await WriteAsync(_foldersPath, _folders);
            if (moved) await PersistConversationsAsync();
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

    private WebConversation GetRequired(Guid id) => _conversations.TryGetValue(id, out WebConversation? value)
        ? value
        : throw new KeyNotFoundException($"Conversation {id} was not found.");

    private WebEvent AppendUnsafe(WebConversation conversation, string type, string? role, string content, string? name = null, string? data = null, string status = "complete")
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

    private async Task PersistConversationsAsync() => await WriteAsync(_conversationsPath, _conversations.Values.ToList());

    private async Task WriteAsync<T>(string path, T value)
    {
        string temporary = path + ".tmp";
        await File.WriteAllTextAsync(temporary, JsonSerializer.Serialize(value, _json));
        File.Move(temporary, path, true);
    }

    private T? Read<T>(string path)
    {
        try { return File.Exists(path) ? JsonSerializer.Deserialize<T>(File.ReadAllText(path), _json) : default; }
        catch (JsonException) { return default; }
    }

    private string Unprotect(string protectedValue)
    {
        if (string.IsNullOrWhiteSpace(protectedValue)) return string.Empty;
        try { return _protector.Unprotect(protectedValue); }
        catch { return string.Empty; }
    }

    private static PublicSettings ToPublic(WebSettings settings) => new(
        settings.OnboardingComplete, settings.Provider, settings.Model,
        NormalizeModels((settings.AvailableModels ?? []).Append(settings.Model)), settings.BaseUrl,
        !string.IsNullOrWhiteSpace(settings.ProtectedApiKey), settings.Profile, settings.ThinkingMode,
        settings.ReasoningEffort, settings.AutoApproveTools, settings.ProductTelemetry, settings.ShowReasoning,
        settings.CustomInstructions);

    private static ConversationSummary ToSummary(WebConversation conversation, string? snippet = null) => new(
        conversation.Id, conversation.Title, conversation.Workspace, conversation.Status, conversation.UpdatedAt,
        conversation.Pinned, conversation.Archived, snippet, conversation.FolderId, conversation.Tags);

    private static string SearchText(WebConversation conversation) => string.Join('\n',
        new[] { conversation.Title, conversation.Workspace }
            .Concat(conversation.Tags)
            .Concat(conversation.Events.SelectMany(item => new[] { item.Content, item.Result, item.Name }))
            .Where(value => !string.IsNullOrWhiteSpace(value)));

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
        .Distinct(StringComparer.Ordinal)
        .OrderBy(model => model, StringComparer.OrdinalIgnoreCase)
        .ToList();

    private T Clone<T>(T value) => JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(value, _json), _json)!;
}
