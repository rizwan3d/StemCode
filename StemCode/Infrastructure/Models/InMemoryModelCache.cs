using StemCode.Application.Abstractions;
using StemCode.Domain.Models;
using System.Collections.Concurrent;

namespace StemCode.Infrastructure.Models;

internal sealed class InMemoryModelCache : IModelCache
{
    /// <summary>
    /// Process-wide instance. ACP and the desktop app build a fresh service host per
    /// session, so a per-host cache would refetch the provider's model list on every
    /// New Chat / Resume. Keys already hash provider kind, base URL and API key.
    /// </summary>
    public static InMemoryModelCache Shared { get; } = new();

    private readonly ConcurrentDictionary<string, CacheEntry> _entries = new();
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task<IReadOnlyList<AvailableModel>> GetOrCreateAsync(
        string cacheKey,
        TimeSpan cacheDuration,
        Func<CancellationToken, Task<IReadOnlyList<AvailableModel>>> valueFactory,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(cacheKey);
        ArgumentNullException.ThrowIfNull(valueFactory);

        if (_entries.TryGetValue(cacheKey, out CacheEntry? cachedEntry) &&
            cachedEntry.ExpiresAtUtc > DateTimeOffset.UtcNow)
        {
            return cachedEntry.Models;
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_entries.TryGetValue(cacheKey, out cachedEntry) &&
                cachedEntry.ExpiresAtUtc > DateTimeOffset.UtcNow)
            {
                return cachedEntry.Models;
            }

            IReadOnlyList<AvailableModel> models = (await valueFactory(cancellationToken))
                .ToArray();

            CacheEntry newEntry = new(
                DateTimeOffset.UtcNow.Add(cacheDuration),
                models);

            _entries[cacheKey] = newEntry;
            return newEntry.Models;
        }
        finally
        {
            _gate.Release();
        }
    }

    private sealed record CacheEntry(
        DateTimeOffset ExpiresAtUtc,
        IReadOnlyList<AvailableModel> Models);
}
