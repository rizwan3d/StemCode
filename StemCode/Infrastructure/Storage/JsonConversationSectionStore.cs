using StemCode.Application.Abstractions;
using StemCode.Application.Models;
using StemCode.Application.Profiles;
using System.Text.Json;

namespace StemCode.Infrastructure.Storage;

internal sealed class JsonConversationSectionStore : IConversationSectionStore
{
    private readonly IUserDataPathProvider _pathProvider;

    public JsonConversationSectionStore(IUserDataPathProvider pathProvider)
    {
        _pathProvider = pathProvider;
    }

    public async Task<ConversationSectionSnapshot?> LoadAsync(
        string sectionId,
        CancellationToken cancellationToken)
    {
        string filePath = GetSectionFilePath(sectionId);
        if (!File.Exists(filePath))
        {
            return null;
        }

        string json = await File.ReadAllTextAsync(filePath, cancellationToken);
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            if (!IsSectionSnapshotJson(json))
            {
                return null;
            }

            ConversationSectionSnapshot? snapshot = JsonSerializer.Deserialize(
                json,
                ConversationSectionStorageJsonContext.Default.ConversationSectionSnapshot);
            return snapshot is null
                ? null
                : NormalizeLegacySnapshot(snapshot);
        }
        catch (JsonException)
        {
            return null;
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    private static bool IsSectionSnapshotJson(string json)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        JsonElement root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("sectionId", out JsonElement sectionId) ||
            sectionId.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        return !string.IsNullOrWhiteSpace(sectionId.GetString());
    }

    public async Task<IReadOnlyList<ConversationSectionSnapshot>> ListAsync(
        CancellationToken cancellationToken)
    {
        string directoryPath = _pathProvider.GetSessionsDirectoryPath();
        if (!Directory.Exists(directoryPath))
        {
            return [];
        }

        List<ConversationSectionSnapshot> snapshots = [];

        foreach (string filePath in Directory.EnumerateFiles(directoryPath, "*.json"))
        {
            cancellationToken.ThrowIfCancellationRequested();

            string sectionId = Path.GetFileNameWithoutExtension(filePath);
            ConversationSectionSnapshot? snapshot = await LoadAsync(sectionId, cancellationToken);
            if (snapshot is not null)
            {
                snapshots.Add(snapshot);
            }
        }

        return snapshots
            .OrderByDescending(static snapshot => snapshot.UpdatedAtUtc)
            .ToArray();
    }

    /// <summary>
    /// Lists session summaries without materializing snapshots. Section files carry the
    /// full turn history plus provider model catalogs, so deserializing every one just to
    /// show a history picker is slow; this streams only the top-level summary fields and
    /// caches each result by file timestamp + length for the life of the process.
    /// </summary>
    public async Task<IReadOnlyList<ConversationSectionListing>> ListSummariesAsync(
        CancellationToken cancellationToken)
    {
        string directoryPath = _pathProvider.GetSessionsDirectoryPath();
        if (!Directory.Exists(directoryPath))
        {
            return [];
        }

        FileInfo[] files = new DirectoryInfo(directoryPath).GetFiles("*.json");
        ConversationSectionListing?[] listings = new ConversationSectionListing?[files.Length];

        await Parallel.ForEachAsync(
            Enumerable.Range(0, files.Length),
            new ParallelOptions
            {
                CancellationToken = cancellationToken,
                MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 1, 8)
            },
            async (index, token) => listings[index] = await GetListingAsync(files[index], token));

        return listings
            .OfType<ConversationSectionListing>()
            .OrderByDescending(static listing => listing.UpdatedAtUtc)
            .ToArray();
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, CachedListing> s_listingCache =
        new(StringComparer.OrdinalIgnoreCase);

    private sealed record CachedListing(
        DateTime LastWriteTimeUtc,
        long Length,
        ConversationSectionListing? Listing);

    private static async Task<ConversationSectionListing?> GetListingAsync(
        FileInfo file,
        CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(Path.GetFileNameWithoutExtension(file.Name), out _))
        {
            return null;
        }

        DateTime lastWriteTimeUtc = file.LastWriteTimeUtc;
        long length = file.Length;
        if (s_listingCache.TryGetValue(file.FullName, out CachedListing? cached) &&
            cached.LastWriteTimeUtc == lastWriteTimeUtc &&
            cached.Length == length)
        {
            return cached.Listing;
        }

        byte[] bytes;
        try
        {
            bytes = await File.ReadAllBytesAsync(file.FullName, cancellationToken);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null; // being written or removed; don't cache, retry next listing
        }

        ConversationSectionListing? listing = TryReadListing(bytes);
        s_listingCache[file.FullName] = new CachedListing(lastWriteTimeUtc, length, listing);
        return listing;
    }

    /// <summary>
    /// Mirrors the validation LoadAsync applies via the snapshot constructor so the picker
    /// lists exactly the sections that can be resumed.
    /// </summary>
    internal static ConversationSectionListing? TryReadListing(ReadOnlySpan<byte> json)
    {
        if (json.StartsWith("﻿"u8))
        {
            json = json[3..];
        }

        string? sectionId = null;
        string? title = null;
        string? activeModelId = null;
        string? agentProfileName = null;
        string? parentSessionId = null;
        DateTimeOffset createdAtUtc = default;
        DateTimeOffset updatedAtUtc = default;
        bool hasProviderProfile = false;
        bool hasAvailableModelIds = false;
        int? turnCount = null;

        try
        {
            Utf8JsonReader reader = new(json, new JsonReaderOptions { CommentHandling = JsonCommentHandling.Skip });
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            {
                return null;
            }

            while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
            {
                string propertyName = reader.GetString()!;
                if (!reader.Read())
                {
                    return null;
                }

                switch (propertyName)
                {
                    case "sectionId":
                        sectionId = ReadOptionalString(ref reader);
                        break;
                    case "title":
                        title = ReadOptionalString(ref reader);
                        break;
                    case "activeModelId":
                        activeModelId = ReadOptionalString(ref reader);
                        break;
                    case "agentProfileName":
                        agentProfileName = ReadOptionalString(ref reader);
                        break;
                    case "parentSessionId":
                        parentSessionId = ReadOptionalString(ref reader);
                        break;
                    case "createdAtUtc":
                        createdAtUtc = reader.GetDateTimeOffset();
                        break;
                    case "updatedAtUtc":
                        updatedAtUtc = reader.GetDateTimeOffset();
                        break;
                    case "providerProfile":
                        hasProviderProfile = reader.TokenType == JsonTokenType.StartObject;
                        reader.Skip();
                        break;
                    case "availableModelIds":
                        hasAvailableModelIds = reader.TokenType == JsonTokenType.StartArray;
                        reader.Skip();
                        break;
                    case "turns":
                        turnCount = CountNonNullArrayItems(ref reader);
                        break;
                    default:
                        reader.Skip();
                        break;
                }
            }
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or FormatException)
        {
            return null;
        }

        Guid parsedParent = default;
        if (string.IsNullOrWhiteSpace(sectionId) ||
            string.IsNullOrWhiteSpace(title) ||
            string.IsNullOrWhiteSpace(activeModelId) ||
            !hasProviderProfile ||
            !hasAvailableModelIds ||
            turnCount is null ||
            updatedAtUtc < createdAtUtc ||
            (!string.IsNullOrWhiteSpace(parentSessionId) && !Guid.TryParse(parentSessionId.Trim(), out parsedParent)))
        {
            return null;
        }

        return new ConversationSectionListing(
            sectionId.Trim(),
            title.Trim(),
            updatedAtUtc,
            activeModelId.Trim(),
            string.IsNullOrWhiteSpace(agentProfileName) ? BuiltInAgentProfiles.BuildName : agentProfileName.Trim(),
            turnCount.Value,
            string.IsNullOrWhiteSpace(parentSessionId) ? null : parsedParent.ToString("D"));
    }

    private static string? ReadOptionalString(ref Utf8JsonReader reader)
    {
        return reader.TokenType switch
        {
            JsonTokenType.String => reader.GetString(),
            JsonTokenType.Null => null,
            _ => throw new JsonException("Expected a string.")
        };
    }

    private static int? CountNonNullArrayItems(ref Utf8JsonReader reader)
    {
        if (reader.TokenType == JsonTokenType.Null)
        {
            return null;
        }

        if (reader.TokenType != JsonTokenType.StartArray)
        {
            throw new JsonException("Expected an array.");
        }

        int count = 0;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            if (reader.TokenType != JsonTokenType.Null)
            {
                count++;
            }

            reader.Skip();
        }

        return count;
    }

    public async Task SaveAsync(
        ConversationSectionSnapshot snapshot,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        string filePath = GetSectionFilePath(snapshot.SectionId);
        string directoryPath = Path.GetDirectoryName(filePath)
            ?? throw new InvalidOperationException("Section path does not contain a parent directory.");

        FilePermissionHelper.EnsurePrivateDirectory(directoryPath);

        await using FileStream stream = new(
            filePath,
            FileMode.Create,
            FileAccess.Write,
            FileShare.None,
            bufferSize: 4096,
            FileOptions.Asynchronous);

        await JsonSerializer.SerializeAsync(
            stream,
            snapshot,
            ConversationSectionStorageJsonContext.Default.ConversationSectionSnapshot,
            cancellationToken);

        await stream.FlushAsync(cancellationToken);
        FilePermissionHelper.EnsurePrivateFile(filePath);
    }

    private string GetSectionFilePath(string sectionId)
    {
        string normalizedSectionId = NormalizeSectionId(sectionId);
        return Path.Combine(
            _pathProvider.GetSessionsDirectoryPath(),
            $"{normalizedSectionId}.json");
    }

    private static string NormalizeSectionId(string sectionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sectionId);

        if (!Guid.TryParse(sectionId.Trim(), out Guid parsedSectionId))
        {
            throw new ArgumentException(
                "Section id must be a valid GUID.",
                nameof(sectionId));
        }

        return parsedSectionId.ToString("D");
    }

    private static ConversationSectionSnapshot NormalizeLegacySnapshot(ConversationSectionSnapshot snapshot)
    {
        ConversationSectionTurn[] normalizedTurns = snapshot.Turns
            .Select(static turn =>
                turn.Status == ConversationTurnStatus.Pending &&
                !string.IsNullOrWhiteSpace(turn.AssistantResponse) &&
                turn.FailureInfo is null
                    ? new ConversationSectionTurn(
                        userInput: turn.UserInput,
                        assistantResponse: turn.AssistantResponse,
                        toolCalls: turn.ToolCalls,
                        toolOutputMessages: turn.ToolOutputMessages,
                        assistantReasoningContent: turn.AssistantReasoningContent,
                        assistantReasoningDetailsJson: turn.AssistantReasoningDetailsJson,
                        status: ConversationTurnStatus.Completed,
                        turnId: turn.TurnId,
                        attachments: turn.Attachments)
                    : turn)
            .ToArray();

        return new ConversationSectionSnapshot(
            snapshot.SectionId,
            snapshot.Title,
            snapshot.CreatedAtUtc,
            snapshot.UpdatedAtUtc,
            snapshot.ProviderProfile,
            snapshot.ActiveModelId,
            snapshot.AvailableModelIds,
            normalizedTurns,
            snapshot.TotalEstimatedOutputTokens,
            snapshot.PendingExecutionPlan,
            snapshot.AgentProfileName,
            snapshot.ReasoningEffort,
            snapshot.ThinkingMode,
            snapshot.SessionState,
            snapshot.WorkspacePath,
            snapshot.ModelContextWindowTokens,
            snapshot.ModelContextMetadata,
            snapshot.ActiveProviderName,
            snapshot.ParentSessionId);
    }
}

/// <summary>Summary fields for a session picker, read without loading the full snapshot.</summary>
internal sealed record ConversationSectionListing(
    string SectionId,
    string Title,
    DateTimeOffset UpdatedAtUtc,
    string ActiveModelId,
    string AgentProfileName,
    int TurnCount,
    string? ParentSessionId);
