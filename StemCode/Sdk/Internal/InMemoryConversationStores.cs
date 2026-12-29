using System.Collections.Concurrent;
using StemCode.Application.Abstractions;
using StemCode.Application.Models;

namespace StemCode.Sdk.Internal;

internal sealed class InMemoryConversationSectionStore : IConversationSectionStore
{
    private readonly ConcurrentDictionary<string, ConversationSectionSnapshot> _snapshots = new(StringComparer.Ordinal);

    public InMemoryConversationSectionStore()
    {
    }

    public InMemoryConversationSectionStore(ConversationSectionSnapshot? seed)
    {
        if (seed is not null)
        {
            _snapshots[seed.SectionId] = seed;
        }
    }

    public Task<ConversationSectionSnapshot?> LoadAsync(string sectionId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _snapshots.TryGetValue(sectionId, out ConversationSectionSnapshot? snapshot);
        return Task.FromResult(snapshot);
    }

    public Task<IReadOnlyList<ConversationSectionSnapshot>> ListAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        IReadOnlyList<ConversationSectionSnapshot> snapshots = _snapshots.Values
            .OrderByDescending(static snapshot => snapshot.UpdatedAtUtc)
            .ToArray();
        return Task.FromResult(snapshots);
    }

    public Task SaveAsync(ConversationSectionSnapshot snapshot, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _snapshots[snapshot.SectionId] = snapshot;
        return Task.CompletedTask;
    }
}

internal sealed class InMemorySessionStore : ISessionStore
{
    private readonly ConcurrentDictionary<string, SessionRecord> _sessions = new(StringComparer.Ordinal);

    public Task<SessionRecord?> LoadAsync(string sessionId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _sessions.TryGetValue(sessionId, out SessionRecord? session);
        return Task.FromResult(session);
    }

    public Task SaveAsync(SessionRecord session, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _sessions[session.SessionId] = session;
        return Task.CompletedTask;
    }
}

internal sealed class NoOpSessionEventLogService : ISessionEventLogService
{
    public string GetStoragePath(string sectionId) => string.Empty;

    public Task RecordUserInputAsync(ReplSessionContext session, string input, CancellationToken cancellationToken) => Completed(cancellationToken);
    public Task RecordAssistantReasoningAsync(ReplSessionContext session, string reasoningText, CancellationToken cancellationToken) => Completed(cancellationToken);
    public Task RecordAssistantOutputAsync(ReplSessionContext session, string outputText, CancellationToken cancellationToken) => Completed(cancellationToken);
    public Task RecordToolCallRequestedAsync(ReplSessionContext session, ConversationToolCall toolCall, CancellationToken cancellationToken) => Completed(cancellationToken);
    public Task RecordToolResultAsync(ReplSessionContext session, ToolInvocationResult invocationResult, CancellationToken cancellationToken) => Completed(cancellationToken);
    public Task RecordExecutionPlanAsync(ReplSessionContext session, ExecutionPlanProgress executionPlanProgress, CancellationToken cancellationToken) => Completed(cancellationToken);
    public Task RecordTurnFailureAsync(ReplSessionContext session, string input, Exception exception, CancellationToken cancellationToken) => Completed(cancellationToken);

    private static Task Completed(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.CompletedTask;
    }
}

internal sealed class NoOpToolAuditLogService : IToolAuditLogService
{
    public Task RecordAsync(
        ConversationToolCall toolCall,
        ToolInvocationResult invocationResult,
        ReplSessionContext session,
        ConversationExecutionPhase executionPhase,
        DateTimeOffset startedAtUtc,
        DateTimeOffset completedAtUtc,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.CompletedTask;
    }

    public string GetStoragePath() => string.Empty;
}
