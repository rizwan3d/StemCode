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
        try
        {
            return await _uiBridge.RequestSelectionAsync(
                new SelectionPromptRequest<StemCode.Domain.Models.OpenAiTransport>(
                    "Select provider API transport",
                    [
                        new("Responses API", StemCode.Domain.Models.OpenAiTransport.Responses),
                        new("Chat Completions API", StemCode.Domain.Models.OpenAiTransport.ChatCompletions)
                    ],
                    "Automatic detection failed. Confirm to save and retry this request."),
                cancellationToken);
        }
        catch (StemCode.Application.Exceptions.PromptCancelledException)
        {
            return null;
        }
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
