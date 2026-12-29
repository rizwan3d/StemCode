using Microsoft.Extensions.DependencyInjection;
using StemCode.Application.Abstractions;
using StemCode.Application.Models;
using StemCode.Domain.Models;
using StemCode.Sdk;

namespace StemCode.Tests.Sdk;

/// <summary>
/// Drives real SDK turns end to end without network access: model discovery
/// and the provider transport are replaced with deterministic fakes.
/// </summary>
internal static class SdkTestHarness
{
    public const string ModelId = "test-model";

    public static StemCodeClientBuilder CreateBuilder(FakeProviderClient provider, string? workspace = null)
    {
        StemCodeClientBuilder builder = StemCodeClient.CreateBuilder()
            .UseOpenAiCompatible("http://localhost:1/v1", "sk-test", ModelId)
            .UseInMemoryStorage()
            .WithWorkspace(workspace ?? Path.GetTempPath())
            .ConfigureServices(services =>
            {
                services.AddSingleton<IModelDiscoveryService>(new FakeModelDiscoveryService());
                services.AddSingleton<IConversationProviderClient>(provider);
            });
        return builder;
    }

    private sealed class FakeModelDiscoveryService : IModelDiscoveryService
    {
        public Task<ModelDiscoveryResult> DiscoverAndSelectAsync(CancellationToken cancellationToken)
        {
            return Task.FromResult(new ModelDiscoveryResult(
                [new AvailableModel(ModelId)],
                ModelId,
                ModelSelectionSource.ConfiguredDefault,
                ConfiguredDefaultModelStatus.Matched,
                ModelId,
                HadDuplicateModelIds: false));
        }
    }
}

/// <summary>Returns scripted OpenAI chat-completion payloads and records every request.</summary>
internal sealed class FakeProviderClient : IConversationProviderClient
{
    private readonly Func<ConversationProviderRequest, string> _reply;
    private readonly List<ConversationProviderRequest> _requests = [];

    public FakeProviderClient(Func<ConversationProviderRequest, string>? reply = null)
    {
        _reply = reply ?? (request => "echo:" + LastUserText(request));
    }

    public IReadOnlyList<ConversationProviderRequest> Requests
    {
        get { lock (_requests) { return _requests.ToArray(); } }
    }

    public Task<ConversationProviderPayload> SendAsync(
        ConversationProviderRequest request,
        CancellationToken cancellationToken)
    {
        lock (_requests)
        {
            _requests.Add(request);
        }

        string text = _reply(request);
        return Task.FromResult(CreatePayload(request.ProviderProfile.ProviderKind, text));
    }

    /// <summary>A reply that makes the fake model call <paramref name="toolName"/> instead of answering.</summary>
    public static string ToolCallReply(string toolName, string argumentsJson = "{}")
    {
        return ToolPrefix + toolName + "|" + argumentsJson;
    }

    public static ConversationProviderPayload CreatePayload(ProviderKind providerKind, string text)
    {
        string message = text.StartsWith(ToolPrefix, StringComparison.Ordinal)
            ? CreateToolCallMessage(text[ToolPrefix.Length..])
            : "{\"role\":\"assistant\",\"content\":" + System.Text.Json.JsonSerializer.Serialize(text) + "}";
        string json = "{\"id\":\"r1\",\"choices\":[{\"index\":0,\"finish_reason\":\"stop\",\"message\":" + message + "}]}";
        return new ConversationProviderPayload(providerKind, json, "r1");
    }

    private const string ToolPrefix = "@tool:";

    private static string CreateToolCallMessage(string spec)
    {
        string[] parts = spec.Split('|', 2);
        return "{\"role\":\"assistant\",\"content\":null,\"tool_calls\":[{\"id\":\"call_" + Guid.NewGuid().ToString("N")[..8] +
            "\",\"type\":\"function\",\"function\":{\"name\":" + System.Text.Json.JsonSerializer.Serialize(parts[0]) +
            ",\"arguments\":" + System.Text.Json.JsonSerializer.Serialize(parts[1]) + "}}]}";
    }

    public static bool HasToolResult(ConversationProviderRequest request)
    {
        return request.Messages.Any(message => message.Role == "tool");
    }

    public static string LastUserText(ConversationProviderRequest request)
    {
        return request.Messages.LastOrDefault(message => message.Role == "user")?.Content ?? string.Empty;
    }
}

/// <summary>A trivial tool that counts how often it really ran.</summary>
internal sealed class ProbeTool(bool requireApproval = false) : ITool
{
    private int _executions;

    public string Name => "sdk_probe";

    public string Description => "Returns a fixed value. Used by SDK tests.";

    public string PermissionRequirements => requireApproval
        ? "{\"approvalMode\":\"RequireApproval\",\"toolTags\":[\"external\"]}"
        : "{\"approvalMode\":\"Automatic\",\"toolTags\":[\"read\"]}";

    public string Schema => "{\"type\":\"object\",\"properties\":{}}";

    public int Executions => Volatile.Read(ref _executions);

    public Task<ToolResult> ExecuteAsync(ToolExecutionContext context, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _executions);
        return Task.FromResult(ToolResult.Success("probe ran", "{\"value\":42}"));
    }

    public static AgentProfile Profile => new()
    {
        Name = "probe-profile",
        Description = "Allows only the probe tool.",
        EnabledTools = new HashSet<string>(StringComparer.Ordinal) { "sdk_probe" },
        PermissionIntent = new AgentProfilePermissionOverlay(
            AgentProfileEditMode.ReadOnly,
            AgentProfileShellMode.SafeInspectionOnly,
            "Test profile.")
    };
}
