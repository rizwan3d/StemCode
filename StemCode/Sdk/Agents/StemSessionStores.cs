using System.Collections.Concurrent;
using System.Text;

namespace StemCode.Sdk;

/// <summary>
/// Storage adapter for serialized sessions. Implement it to keep sessions in a
/// database, blob store, cache, or anywhere else; <see cref="InMemoryStemSessionStore"/>
/// and <see cref="FileStemSessionStore"/> are provided.
/// </summary>
public interface IStemSessionStore
{
    ValueTask SaveAsync(string sessionId, string serializedSession, CancellationToken cancellationToken = default);

    /// <summary>Returns the serialized session, or null when it does not exist.</summary>
    ValueTask<string?> LoadAsync(string sessionId, CancellationToken cancellationToken = default);

    /// <summary>Deletes a session. Returns false when it did not exist.</summary>
    ValueTask<bool> DeleteAsync(string sessionId, CancellationToken cancellationToken = default);

    ValueTask<IReadOnlyList<string>> ListAsync(CancellationToken cancellationToken = default);
}

/// <summary>Process-local session store.</summary>
public sealed class InMemoryStemSessionStore : IStemSessionStore
{
    private readonly ConcurrentDictionary<string, string> _sessions = new(StringComparer.Ordinal);

    public ValueTask SaveAsync(string sessionId, string serializedSession, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(serializedSession);
        cancellationToken.ThrowIfCancellationRequested();
        _sessions[sessionId] = serializedSession;
        return ValueTask.CompletedTask;
    }

    public ValueTask<string?> LoadAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(_sessions.TryGetValue(sessionId, out string? value) ? value : null);
    }

    public ValueTask<bool> DeleteAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(_sessions.TryRemove(sessionId, out _));
    }

    public ValueTask<IReadOnlyList<string>> ListAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        IReadOnlyList<string> ids = _sessions.Keys.Order(StringComparer.Ordinal).ToArray();
        return ValueTask.FromResult(ids);
    }
}

/// <summary>Stores each session as a JSON file in a directory. Writes are atomic.</summary>
public sealed class FileStemSessionStore : IStemSessionStore
{
    private const string Extension = ".stemsession.json";
    private readonly string _directory;

    public FileStemSessionStore(string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        _directory = Path.GetFullPath(directory);
    }

    public async ValueTask SaveAsync(string sessionId, string serializedSession, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serializedSession);
        string path = GetPath(sessionId);
        Directory.CreateDirectory(_directory);

        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllTextAsync(temporary, serializedSession, new UTF8Encoding(false), cancellationToken)
                .ConfigureAwait(false);
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary))
            {
                File.Delete(temporary);
            }
        }
    }

    public async ValueTask<string?> LoadAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        string path = GetPath(sessionId);
        try
        {
            return await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    public ValueTask<bool> DeleteAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string path = GetPath(sessionId);
        if (!File.Exists(path))
        {
            return ValueTask.FromResult(false);
        }

        File.Delete(path);
        return ValueTask.FromResult(true);
    }

    public ValueTask<IReadOnlyList<string>> ListAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        IReadOnlyList<string> ids = Directory.Exists(_directory)
            ? Directory.EnumerateFiles(_directory, "*" + Extension)
                .Select(static file => Path.GetFileName(file)[..^Extension.Length])
                .Order(StringComparer.Ordinal)
                .ToArray()
            : [];
        return ValueTask.FromResult(ids);
    }

    private string GetPath(string sessionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        foreach (char character in sessionId)
        {
            if (!(char.IsAsciiLetterOrDigit(character) || character is '-' or '_' or '.') ||
                sessionId.Contains("..", StringComparison.Ordinal))
            {
                throw new ArgumentException(
                    "Session ids stored on disk may contain only letters, digits, '-', '_' and '.'.",
                    nameof(sessionId));
            }
        }

        return Path.Combine(_directory, sessionId + Extension);
    }
}

/// <summary>Saves and loads sessions through an <see cref="IStemSessionStore"/>.</summary>
public static class StemSessionStoreExtensions
{
    /// <summary>Serializes the session and saves it under its id.</summary>
    public static async ValueTask SaveSessionAsync(
        this IStemAgent agent,
        StemSession session,
        IStemSessionStore store,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(agent);
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(store);

        string serialized = await agent.SerializeSessionAsync(session, cancellationToken).ConfigureAwait(false);
        await store.SaveAsync(session.Id, serialized, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Loads and restores a session, or returns null when the store does not have it.</summary>
    public static async ValueTask<StemSession?> LoadSessionAsync(
        this IStemAgent agent,
        string sessionId,
        IStemSessionStore store,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(agent);
        ArgumentNullException.ThrowIfNull(store);

        string? serialized = await store.LoadAsync(sessionId, cancellationToken).ConfigureAwait(false);
        return serialized is null
            ? null
            : await agent.DeserializeSessionAsync(serialized, cancellationToken).ConfigureAwait(false);
    }
}
