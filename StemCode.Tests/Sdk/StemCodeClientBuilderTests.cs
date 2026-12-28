using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Moq;
using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using StemCode.Application.Abstractions;
using StemCode.Application.Backend;
using StemCode.Application.Models;
using StemCode.Application.Profiles;
using StemCode.Domain.Models;
using StemCode.Infrastructure.Configuration;
using StemCode.Sdk;

namespace StemCode.Tests.Sdk;

public sealed class StemCodeClientBuilderTests
{
    [Fact]
    public void Build_Should_UseSdkSurface_UnlessEmbeddingAppOverridesIt()
    {
        InvokeBuildArgs(StemCodeClient.CreateBuilder().UseOllama())
            .Should().ContainInOrder("--surface", BackendRuntimeOptions.SdkSurface);

        InvokeBuildArgs(StemCodeClient.CreateBuilder().UseOllama()
                .WithAppSurface(BackendRuntimeOptions.WebSurface))
            .Should().ContainInOrder("--surface", BackendRuntimeOptions.WebSurface);
    }

    [Fact]
    public void Build_Should_Throw_When_NoProviderConfigured()
    {
        StemCodeClientBuilder builder = StemCodeClient.CreateBuilder();

        Action act = () => builder.Build();

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*provider must be configured*");
    }

    [Fact]
    public void Build_Should_Throw_When_HostedProviderHasNoApiKey()
    {
        StemCodeClientBuilder builder = StemCodeClient.CreateBuilder()
            .UseOpenAi(string.Empty);

        Action act = () => builder.Build();

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*API key is required*");
    }

    [Fact]
    public void Build_Should_Succeed_For_KeylessLocalProvider()
    {
        StemCodeClientBuilder builder = StemCodeClient.CreateBuilder()
            .UseOllama();

        StemCodeClient client = builder.Build();

        client.Should().NotBeNull();
    }

    [Fact]
    public void Build_Should_Succeed_For_HostedProviderWithApiKey()
    {
        StemCodeClientBuilder builder = StemCodeClient.CreateBuilder()
            .UseAnthropic("sk-test", "claude-opus-4-8")
            .WithWorkspace(Directory.GetCurrentDirectory())
            .AutoApproveTools();

        StemCodeClient client = builder.Build();

        client.Should().NotBeNull();
    }

    [Fact]
    public void WithWorkspace_Should_CreateSessionsInConfiguredWorkspace()
    {
        string workspace = Path.Combine(
            Path.GetTempPath(),
            "stemcode-sdk-workspace-tests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workspace);
        try
        {
            StemCodeClientBuilder builder = StemCodeClient.CreateBuilder()
                .UseOllama()
                .WithWorkspace(workspace);

            InspectSdkHostServices(builder, serviceProvider =>
            {
                IAgentProfileResolver profiles = serviceProvider.GetRequiredService<IAgentProfileResolver>();
                IReplSectionService sections = serviceProvider.GetRequiredService<IReplSectionService>();

                ReplSessionContext session = sections.CreateNewAsync(
                        "StemCode",
                        new AgentProviderProfile(ProviderKind.Ollama, null),
                        "test-model",
                        ["test-model"],
                        profiles.Resolve("sdk"),
                        null,
                        null,
                        null,
                        CancellationToken.None)
                    .GetAwaiter()
                    .GetResult();

                session.WorkspacePath.Should().Be(Path.GetFullPath(workspace));
            });
        }
        finally
        {
            Directory.Delete(workspace, recursive: true);
        }
    }

    [Fact]
    public void WithThinkingMode_Should_RejectUnsupportedValue()
    {
        StemCodeClientBuilder builder = StemCodeClient.CreateBuilder();

        Action act = () => builder.WithThinkingMode("turbo");

        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void UseProvider_Should_AcceptExplicitProfile()
    {
        AgentProviderProfile profile = new(ProviderKind.OpenAiCompatible, "https://api.example.com/v1");

        StemCodeClient client = StemCodeClient.CreateBuilder()
            .UseProvider(profile, "sk-test")
            .Build();

        client.Should().NotBeNull();
    }

    [Fact]
    public void UseBuildTool_Should_SelectBuildProfile()
    {
        StemCodeClientBuilder builder = StemCodeClient.CreateBuilder()
            .UseOllama()
            .UseBuildTool();

        string[] args = InvokeBuildArgs(builder);

        args.Should().ContainInOrder("--profile", StemCodeBuildTools.ProfileName);
    }

    [Fact]
    public void Build_Should_DefaultToNeutralToolFreeProfile()
    {
        StemCodeClientBuilder builder = StemCodeClient.CreateBuilder()
            .UseOllama();

        InvokeBuildArgs(builder).Should().ContainInOrder("--profile", "sdk");
        InspectSdkServices(builder, serviceProvider =>
        {
            IAgentProfile profile = serviceProvider
                .GetRequiredService<IAgentProfileResolver>()
                .Resolve("sdk");

            profile.EnabledTools.Should().BeEmpty();
            profile.AllowDynamicTools.Should().BeFalse();
            profile.IncludeWorkspaceContext.Should().BeFalse();
            profile.SystemPrompt.Should().BeNull();
        });
    }

    [Fact]
    public void WithoutTools_Should_ResetAnExplicitBuildProfile()
    {
        StemCodeClientBuilder builder = StemCodeClient.CreateBuilder()
            .UseOllama()
            .UseBuildTool()
            .WithoutTools();

        InvokeBuildArgs(builder).Should().ContainInOrder("--profile", "sdk");
    }

    [Fact]
    public void ThinkingAndReasoningEffort_Should_BeConfiguredIndependently()
    {
        StemCodeClientBuilder builder = StemCodeClient.CreateBuilder()
            .UseOllama()
            .WithThinkingEnabled(false)
            .WithReasoningEffort(ReasoningEffort.Low);

        InvokeBuildArgs(builder).Should().ContainInOrder("--thinking", ThinkingModeOptions.Off);
        InspectSdkServices(builder, serviceProvider =>
        {
            AgentConfiguration? configuration = serviceProvider
                .GetRequiredService<IAgentConfigurationStore>()
                .LoadAsync(CancellationToken.None)
                .GetAwaiter()
                .GetResult();

            configuration!.ReasoningEffort.Should().Be(ReasoningEffortOptions.Low);
        });
    }

    [Fact]
    public void Build_Should_DefaultSdkConversationToNoSystemPrompt()
    {
        ConversationOptions conversation = ResolveSdkConversationOptions(
            StemCodeClient.CreateBuilder()
                .UseOllama());

        conversation.SystemPromptMode.Should().Be(ConversationSystemPromptMode.None);
        conversation.SystemPrompt.Should().BeNull();
    }

    [Fact]
    public void Build_Should_DisableProductTelemetryByDefault()
    {
        ApplicationOptions options = ResolveSdkApplicationOptions(
            StemCodeClient.CreateBuilder()
                .UseOllama());

        options.Telemetry.Enabled.Should().BeFalse();
    }

    [Fact]
    public void EnableProductTelemetry_Should_EnableBuiltInProductTelemetry()
    {
        ApplicationOptions options = ResolveSdkApplicationOptions(
            StemCodeClient.CreateBuilder()
                .UseOllama()
                .EnableProductTelemetry());

        options.Telemetry.Enabled.Should().BeTrue();
    }

    [Fact]
    public void WithSystemPrompt_Should_ConfigureCustomSystemPrompt()
    {
        ConversationOptions conversation = ResolveSdkConversationOptions(
            StemCodeClient.CreateBuilder()
                .UseOllama()
                .WithSystemPrompt("  Follow SDK caller rules.  "));

        conversation.SystemPromptMode.Should().Be(ConversationSystemPromptMode.Exact);
        conversation.SystemPrompt.Should().Be("Follow SDK caller rules.");
    }

    [Fact]
    public void WithExactSystemPrompt_Should_NotComposeStemCodeIdentity()
    {
        const string prompt = "  You are a clinical note generator.\n";
        ApplicationOptions options = ResolveSdkApplicationOptions(
            StemCodeClient.CreateBuilder()
                .UseOllama()
                .WithExactSystemPrompt(prompt));

        ConversationSettings settings = ApplicationSettingsFactory.CreateConversationSettings(options);

        settings.ExactSystemPrompt.Should().BeTrue();
        settings.SystemPrompt.Should().Be(prompt);
        settings.SystemPrompt.Should().NotContain("StemCode");
    }

    [Fact]
    public void UseProfile_Should_RegisterCustomProfileAndMemoryOnlyStorage()
    {
        AgentProfile profile = new()
        {
            Name = "clinical-note",
            Description = "Clinical note generation.",
            SystemPrompt = "Generate a clinical note.",
            EnabledTools = new HashSet<string>(StringComparer.Ordinal),
            Persistence = PersistenceMode.MemoryOnly
        };

        InspectSdkServices(
            StemCodeClient.CreateBuilder().UseOllama().UseProfile(profile),
            serviceProvider =>
            {
                serviceProvider.GetRequiredService<IAgentProfileResolver>()
                    .Resolve("clinical-note")
                    .Should().BeSameAs(profile);
                serviceProvider.GetRequiredService<IConversationSectionStore>()
                    .GetType().Name.Should().Be("InMemoryConversationSectionStore");
                serviceProvider.GetRequiredService<ISessionEventLogService>()
                    .GetStoragePath("section").Should().BeEmpty();
            });
    }

    [Fact]
    public void ConfigureRequestAndDiagnostics_Should_SeeFinalPromptFreeMetadata()
    {
        PreparedRequestMetadata? observed = null;
        InspectSdkServices(
            StemCodeClient.CreateBuilder()
                .UseOllama(model: "test-model")
                .ConfigureRequest(request => request with
                {
                    AvailableTools = [],
                    ReasoningEffort = null
                })
                .OnRequestPrepared(metadata => observed = metadata),
            serviceProvider =>
            {
                IConversationRequestTransformer transformer = serviceProvider
                    .GetRequiredService<IConversationRequestTransformer>();
                ConversationProviderRequest request = new(
                    new AgentProviderProfile(ProviderKind.Ollama, "http://localhost:11434/v1"),
                    "local",
                    "test-model",
                    [],
                    "secret prompt",
                    [new ToolDefinition("shell", "Shell", JsonDocument.Parse("{}").RootElement)],
                    ReasoningEffort: ReasoningEffortOptions.High,
                    ThinkingMode: ThinkingModeOptions.On);

                ConversationProviderRequest transformed = transformer.Transform(request);

                transformed.AvailableTools.Should().BeEmpty();
                transformed.ReasoningEffort.Should().BeNull();
            });

        observed.Should().NotBeNull();
        observed!.Model.Should().Be("test-model");
        observed.ToolCount.Should().Be(0);
        observed.ReasoningEffort.Should().BeNull();
        observed.ToString().Should().NotContain("secret prompt");
    }

    [Fact]
    public void UseStemCodeSystemPrompt_Should_ConfigureBuiltInSystemPrompt()
    {
        ConversationOptions conversation = ResolveSdkConversationOptions(
            StemCodeClient.CreateBuilder()
                .UseOllama()
                .UseStemCodeSystemPrompt());

        conversation.SystemPromptMode.Should().Be(ConversationSystemPromptMode.StemCode);
        conversation.SystemPrompt.Should().BeNull();
    }

    [Fact]
    public void WithoutSystemPrompt_Should_ClearPreviouslyConfiguredSystemPrompt()
    {
        ConversationOptions conversation = ResolveSdkConversationOptions(
            StemCodeClient.CreateBuilder()
                .UseOllama()
                .WithSystemPrompt("Use custom prompt.")
                .WithoutSystemPrompt());

        conversation.SystemPromptMode.Should().Be(ConversationSystemPromptMode.None);
        conversation.SystemPrompt.Should().BeNull();
    }

    [Fact]
    public void BuildToolsAll_Should_MatchBuildProfileToolList()
    {
        StemCodeBuildTools.All.Should().BeEquivalentTo(BuiltInAgentProfiles.Build.EnabledTools);
    }

    [Fact]
    public void WithOpenTelemetryTracing_Should_EmitProviderRequestActivity()
    {
        List<Activity> stoppedActivities = [];
        using ActivityListener listener = new()
        {
            ShouldListenTo = source => source.Name == StemCodeObservability.ActivitySourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = stoppedActivities.Add
        };
        ActivitySource.AddActivityListener(listener);

        InspectSdkServices(
            StemCodeClient.CreateBuilder()
                .UseOllama()
                .WithOpenTelemetryTracing(),
            serviceProvider =>
            {
                IProductTelemetry telemetry = serviceProvider.GetRequiredService<IProductTelemetry>();

                telemetry.TrackProviderRequest(
                    "OpenAi",
                    success: true,
                    TimeSpan.FromMilliseconds(12),
                    streamed: true,
                    TimeSpan.FromMilliseconds(3),
                    retryCount: 2);
            });

        Activity activity = stoppedActivities.Should()
            .ContainSingle(candidate => candidate.OperationName == "stemcode.provider_request")
            .Subject;
        activity.Source.Name.Should().Be(StemCodeObservability.ActivitySourceName);
        activity.TagObjects.Should().Contain(tag =>
            tag.Key == "stemcode.provider.name" &&
            Equals(tag.Value, "OpenAi"));
        activity.TagObjects.Should().Contain(tag =>
            tag.Key == "stemcode.retry_count" &&
            Equals(tag.Value, 2));
    }

    private static string[] InvokeBuildArgs(StemCodeClientBuilder builder)
    {
        MethodInfo method = typeof(StemCodeClientBuilder).GetMethod(
            "BuildArgs",
            BindingFlags.Instance | BindingFlags.NonPublic)!;

        return (string[])method.Invoke(builder, [])!;
    }

    private static ConversationOptions ResolveSdkConversationOptions(StemCodeClientBuilder builder)
    {
        return ResolveSdkApplicationOptions(builder).Conversation;
    }

    private static ApplicationOptions ResolveSdkApplicationOptions(StemCodeClientBuilder builder)
    {
        ApplicationOptions? options = null;
        InspectSdkServices(
            builder,
            serviceProvider => options = serviceProvider
                .GetRequiredService<IOptions<ApplicationOptions>>()
                .Value);

        return options!;
    }

    private static void InspectSdkServices(
        StemCodeClientBuilder builder,
        Action<IServiceProvider> inspect)
    {
        StemCodeClient client = builder.Build();
        try
        {
            StemCodeBackend backend = GetPrivateField<StemCodeBackend>(client, "_backend");
            Action<IServiceCollection> configureServices =
                GetPrivateField<Action<IServiceCollection>>(backend, "_configureServices");

            ServiceCollection services = new();
            services.AddLogging();
            services.AddOptions();
            services.AddHttpClient();
            configureServices(services);

            using ServiceProvider serviceProvider = services.BuildServiceProvider();
            inspect(serviceProvider);
        }
        finally
        {
            client.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    private static void InspectSdkHostServices(
        StemCodeClientBuilder builder,
        Action<IServiceProvider> inspect)
    {
        StemCodeClient client = builder.Build();
        try
        {
            StemCodeBackend backend = GetPrivateField<StemCodeBackend>(client, "_backend");
            Action<IServiceCollection> configureServices =
                GetPrivateField<Action<IServiceCollection>>(backend, "_configureServices");

            HostApplicationBuilder hostBuilder = Host.CreateApplicationBuilder();
            StemCode.Application.DependencyInjection.ServiceCollectionExtensions.AddApplication(hostBuilder.Services);
            StemCode.Infrastructure.DependencyInjection.ServiceCollectionExtensions.AddInfrastructure(
                hostBuilder.Services,
                hostBuilder.Configuration);
            configureServices(hostBuilder.Services);
            hostBuilder.Services.AddSingleton(Mock.Of<IApiKeySecretStore>());
            hostBuilder.Services.AddSingleton(Mock.Of<IConversationProviderClient>());
            hostBuilder.Services.AddSingleton(Mock.Of<IConversationResponseMapper>());

            using IHost host = hostBuilder.Build();
            inspect(host.Services);
        }
        finally
        {
            client.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    private static T GetPrivateField<T>(object instance, string fieldName)
        where T : class
    {
        FieldInfo field = instance.GetType().GetField(
            fieldName,
            BindingFlags.Instance | BindingFlags.NonPublic)!;

        return (T)field.GetValue(instance)!;
    }
}
