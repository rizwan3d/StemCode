using StemCode.Application.Abstractions;
using StemCode.Application.Models;

namespace StemCode.Application.UI;

public sealed class UiConversationProgressSink : IConversationProgressSink
{
    private readonly IUiBridge _uiBridge;

    public UiConversationProgressSink(IUiBridge uiBridge)
    {
        _uiBridge = uiBridge;
    }

    public async Task<StemCode.Domain.Models.OpenAiTransport?> SelectTransportAsync(CancellationToken cancellationToken)
    {
        if (!_uiBridge.SupportsInteractiveTransportSelection) return null;
        return await _uiBridge.RequestSelectionAsync(
            new SelectionPromptRequest<StemCode.Domain.Models.OpenAiTransport>(
                "Select provider API transport",
                [
                    new("Responses API", StemCode.Domain.Models.OpenAiTransport.Responses),
                    new("Chat Completions API", StemCode.Domain.Models.OpenAiTransport.ChatCompletions)
                ],
                "Neither endpoint was accepted. Check your provider's supported API and base URL. Choose a transport to retry the current request once, or cancel."),
            cancellationToken);
    }

    public Task ReportAssistantReasoningAsync(
        string reasoningText,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _uiBridge.ShowAssistantReasoning(reasoningText);
        return Task.CompletedTask;
    }

    public Task ReportAssistantMessageChunkAsync(
        string text,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _uiBridge.ShowAssistantMessageChunk(text);
        return Task.CompletedTask;
    }

    public Task ReportExecutionPlanAsync(
        ExecutionPlanProgress executionPlanProgress,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _uiBridge.ShowExecutionPlan(executionPlanProgress);
        return Task.CompletedTask;
    }

    public Task ReportToolCallsStartedAsync(
        IReadOnlyList<ConversationToolCall> toolCalls,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _uiBridge.ShowToolCalls(toolCalls);
        return Task.CompletedTask;
    }

    public Task ReportToolResultsAsync(
        ToolExecutionBatchResult toolExecutionResult,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _uiBridge.ShowToolResults(toolExecutionResult);
        return Task.CompletedTask;
    }

    public Task ReportProviderRetryAsync(
        ProviderRetryProgress providerRetryProgress,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _uiBridge.ShowProviderRetry(providerRetryProgress);
        return Task.CompletedTask;
    }
}
