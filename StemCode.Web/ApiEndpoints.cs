using System.Text;
using System.Text.Json;
using StemCode.Application.Exceptions;
using StemCode.Application.Models;
using StemCode.Sdk;

namespace StemCode.Web;

public static class ApiEndpoints
{
    public const int MaxPromptLength = 200_000;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly byte[] KeepAlive = Encoding.UTF8.GetBytes(": keep-alive\n\n");

    public static void MapStemCodeApi(this WebApplication app)
    {
        RouteGroupBuilder api = app.MapGroup("/api");

        api.MapGet("/bootstrap", async (WebStateStore store, WorkspaceBrowser browser) => Results.Ok(new
        {
            settings = await store.GetPublicSettingsAsync(),
            providers = WebProviders.Options(),
            profiles = ListProfiles(null),
            reasoningEfforts = ReasoningEffortOptions.SupportedValues,
            thinkingModes = ThinkingModeOptions.SupportedValues,
            commands = WebCommandPolicy.Commands,
            roots = browser.Roots,
            conversations = await store.ListConversationsAsync(),
            folders = await store.ListFoldersAsync(),
            prompts = await store.ListPromptsAsync(),
            tags = await store.ListTagsAsync(),
            limits = new { maxAttachments = AgentJobService.MaxAttachments, maxAttachmentBytes = AgentJobService.MaxAttachmentBytes, maxPromptLength = MaxPromptLength }
        }));

        // Built-in profiles plus those a workspace defines in its .stemcode folder.
        api.MapGet("/profiles", (string? workspace, WorkspaceBrowser browser) =>
        {
            if (string.IsNullOrWhiteSpace(workspace)) return Results.Ok(ListProfiles(null));
            try { return Results.Ok(ListProfiles(browser.ValidateSelection(workspace))); }
            catch (Exception exception) when (exception is UnauthorizedAccessException or IOException or ArgumentException)
            { return Results.BadRequest(new { error = exception.Message }); }
        });

        api.MapPut("/settings", async (SaveSettingsRequest request, WebStateStore store) =>
        {
            try { return Results.Ok(await store.SaveSettingsAsync(request)); }
            catch (ArgumentException exception) { return Results.BadRequest(new { error = exception.Message }); }
        });

        api.MapPatch("/settings/agent", async (UpdateAgentPreferencesRequest request, WebStateStore store) =>
        {
            try { return Results.Ok(await store.UpdateAgentPreferencesAsync(request)); }
            catch (ArgumentException exception) { return Results.BadRequest(new { error = exception.Message }); }
            catch (InvalidOperationException exception) { return Results.Conflict(new { error = exception.Message }); }
        });

        api.MapGet("/models", async (WebModelDiscoveryService discovery, CancellationToken cancellationToken) =>
        {
            try { return Results.Ok(await discovery.RefreshAsync(cancellationToken)); }
            catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or HttpRequestException or JsonException or ModelProviderException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
            { return Results.Json(new { error = DescribeDiscoveryFailure(exception) }, statusCode: StatusCodes.Status502BadGateway); }
        });

        api.MapPatch("/settings/model", async (SelectModelRequest request, WebStateStore store) =>
        {
            if (string.IsNullOrWhiteSpace(request.Model))
                return Results.BadRequest(new { error = "Model is required." });
            try { return Results.Ok(await store.SelectModelAsync(request.Model)); }
            catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
            { return Results.BadRequest(new { error = exception.Message }); }
        });

        api.MapGet("/workspaces", (string? path, bool? showHidden, WorkspaceBrowser browser) =>
        {
            try { return Results.Ok(browser.List(path, showHidden ?? false)); }
            catch (Exception exception) when (exception is UnauthorizedAccessException or IOException or ArgumentException)
            { return Results.BadRequest(new { error = exception.Message }); }
        });

        // Files for @-mentions in the composer.
        api.MapGet("/files", (string? workspace, string? query, WorkspaceBrowser browser) =>
        {
            if (string.IsNullOrWhiteSpace(workspace)) return Results.BadRequest(new { error = "Choose a workspace first." });
            try { return Results.Ok(browser.SearchFiles(workspace, query)); }
            catch (Exception exception) when (exception is UnauthorizedAccessException or IOException or ArgumentException)
            { return Results.BadRequest(new { error = exception.Message }); }
        });

        api.MapPost("/workspaces", (CreateDirectoryRequest request, WorkspaceBrowser browser) =>
        {
            try { return Results.Ok(browser.CreateDirectory(request.Path, request.Name)); }
            catch (Exception exception) when (exception is UnauthorizedAccessException or IOException or ArgumentException)
            { return Results.BadRequest(new { error = exception.Message }); }
        });

        api.MapPost("/conversations", async (CreateConversationRequest request, WorkspaceBrowser browser, WebStateStore store) =>
        {
            if (string.IsNullOrWhiteSpace(request.Workspace)) return Results.BadRequest(new { error = "Select a workspace first." });
            try
            {
                string workspace = browser.ValidateSelection(request.Workspace);
                return Results.Ok(await store.CreateConversationAsync(workspace, request.Title));
            }
            catch (Exception exception) when (exception is UnauthorizedAccessException or IOException or ArgumentException)
            { return Results.BadRequest(new { error = exception.Message }); }
        });

        api.MapGet("/conversations", async (string? query, bool? includeArchived, WebStateStore store) =>
            Results.Ok(await store.ListConversationsAsync(query, includeArchived ?? false)));
        api.MapGet("/conversations/{id:guid}", async (Guid id, WebStateStore store) =>
            await store.GetConversationAsync(id) is { } conversation ? Results.Ok(conversation) : Results.NotFound(new { error = "Task not found." }));

        api.MapPatch("/conversations/{id:guid}", async (Guid id, UpdateConversationRequest request, WebStateStore store, AgentJobService jobs) =>
        {
            if (request.Title is not null && string.IsNullOrWhiteSpace(request.Title)) return Results.BadRequest(new { error = "Title is required." });
            if (request.Title?.Trim().Length > 100) return Results.BadRequest(new { error = "Title may not exceed 100 characters." });
            if (request is { Title: null, Pinned: null, Archived: null, FolderId: null, Tags: null, Instructions: null })
                return Results.BadRequest(new { error = "No conversation changes were supplied." });
            try
            {
                WebConversation updated = await store.UpdateConversationAsync(id, request);
                jobs.NotifyChanged(id);
                return Results.Ok(updated);
            }
            catch (KeyNotFoundException) { return Results.NotFound(new { error = "Task not found." }); }
            catch (ArgumentException exception) { return Results.BadRequest(new { error = exception.Message }); }
        });

        api.MapGet("/conversations/{id:guid}/export", async (Guid id, string? format, WebStateStore store) =>
        {
            if (await store.GetConversationAsync(id) is not { } conversation) return Results.NotFound(new { error = "Task not found." });
            try
            {
                (byte[] content, string contentType, string extension) = ConversationExporter.Export(conversation, format);
                return Results.File(content, contentType, ConversationExporter.FileName(conversation, extension));
            }
            catch (ArgumentException exception) { return Results.BadRequest(new { error = exception.Message }); }
        });

        api.MapPost("/conversations/import", async (HttpRequest httpRequest, string? workspace, WorkspaceBrowser browser, WebStateStore store) =>
        {
            WebConversation? source;
            try { source = await JsonSerializer.DeserializeAsync<WebConversation>(httpRequest.Body, Json, httpRequest.HttpContext.RequestAborted); }
            catch (JsonException) { return Results.BadRequest(new { error = "The file is not a StemCode conversation export." }); }
            if (source?.Events is null || source.Events.Count == 0)
                return Results.BadRequest(new { error = "The file is not a StemCode conversation export." });

            // Prefer the exported workspace when this server allows it; otherwise use the caller's current one.
            string? target = null;
            foreach (string? candidate in new[] { source.Workspace, workspace })
            {
                if (string.IsNullOrWhiteSpace(candidate)) continue;
                try { target = browser.ValidateSelection(candidate); break; }
                catch (Exception exception) when (exception is UnauthorizedAccessException or IOException or ArgumentException) { }
            }
            if (target is null)
                return Results.BadRequest(new { error = "Select a workspace on this server before importing." });
            try { return Results.Ok(await store.ImportConversationAsync(source, target)); }
            catch (ArgumentException exception) { return Results.BadRequest(new { error = exception.Message }); }
        });

        api.MapPost("/conversations/{id:guid}/clone", async (Guid id, WebStateStore store) =>
            await store.GetConversationAsync(id) is { } conversation
                ? Results.Ok(await store.ImportConversationAsync(conversation, conversation.Workspace, " (copy)"))
                : Results.NotFound(new { error = "Task not found." }));

        api.MapPost("/conversations/{id:guid}/retry", async (Guid id, WebStateStore store, AgentJobService jobs) =>
        {
            if (await store.GetConversationAsync(id) is not { } conversation) return Results.NotFound(new { error = "Task not found." });
            if (WebStateStore.BusyStatuses.Contains(conversation.Status) || jobs.IsActive(id))
                return Results.Conflict(new { error = "Wait for the current task to finish before retrying." });
            if (await RequireSetupAsync(store) is { } setup) return setup;
            try
            {
                return await jobs.RetryAsync(id)
                    ? Results.Accepted()
                    : Results.BadRequest(new { error = "There is no prompt to retry." });
            }
            catch (InvalidOperationException exception) { return Results.Conflict(new { error = exception.Message }); }
        });

        api.MapPatch("/conversations/{id:guid}/events/{sequence:long}", async (Guid id, long sequence, RateEventRequest request, WebStateStore store, AgentJobService jobs) =>
        {
            try
            {
                WebEvent item = await store.RateEventAsync(id, sequence, request);
                jobs.NotifyChanged(id);
                return Results.Ok(item);
            }
            catch (KeyNotFoundException) { return Results.NotFound(new { error = "Response not found." }); }
            catch (ArgumentException exception) { return Results.BadRequest(new { error = exception.Message }); }
        });

        api.MapGet("/tags", async (WebStateStore store) => Results.Ok(await store.ListTagsAsync()));

        api.MapGet("/folders", async (WebStateStore store) => Results.Ok(await store.ListFoldersAsync()));
        api.MapPost("/folders", async (SaveFolderRequest request, WebStateStore store) =>
        {
            try { return Results.Ok(await store.CreateFolderAsync(request.Name)); }
            catch (ArgumentException exception) { return Results.BadRequest(new { error = exception.Message }); }
        });
        api.MapPatch("/folders/{id:guid}", async (Guid id, SaveFolderRequest request, WebStateStore store) =>
        {
            try { return Results.Ok(await store.RenameFolderAsync(id, request.Name)); }
            catch (KeyNotFoundException) { return Results.NotFound(new { error = "Folder not found." }); }
            catch (ArgumentException exception) { return Results.BadRequest(new { error = exception.Message }); }
        });
        api.MapDelete("/folders/{id:guid}", async (Guid id, WebStateStore store) =>
            await store.DeleteFolderAsync(id) ? Results.NoContent() : Results.NotFound(new { error = "Folder not found." }));

        api.MapGet("/prompts", async (WebStateStore store) => Results.Ok(await store.ListPromptsAsync()));
        api.MapPost("/prompts", async (SavePromptRequest request, WebStateStore store) =>
        {
            try { return Results.Ok(await store.SavePromptAsync(null, request)); }
            catch (ArgumentException exception) { return Results.BadRequest(new { error = exception.Message }); }
        });
        api.MapPut("/prompts/{id:guid}", async (Guid id, SavePromptRequest request, WebStateStore store) =>
        {
            try { return Results.Ok(await store.SavePromptAsync(id, request)); }
            catch (KeyNotFoundException) { return Results.NotFound(new { error = "Prompt not found." }); }
            catch (ArgumentException exception) { return Results.BadRequest(new { error = exception.Message }); }
        });
        api.MapDelete("/prompts/{id:guid}", async (Guid id, WebStateStore store) =>
            await store.DeletePromptAsync(id) ? Results.NoContent() : Results.NotFound(new { error = "Prompt not found." }));

        api.MapPost("/conversations/{id:guid}/messages", async (Guid id, SendMessageRequest request, WebStateStore store, AgentJobService jobs) =>
        {
            if (string.IsNullOrWhiteSpace(request.Content)) return Results.BadRequest(new { error = "Message is required." });
            if (request.Content.Length > MaxPromptLength) return Results.BadRequest(new { error = $"Messages may not exceed {MaxPromptLength:N0} characters." });
            if (!await store.ExistsAsync(id)) return Results.NotFound(new { error = "Task not found." });
            if (await RequireSetupAsync(store) is { } setup) return setup;
            try { await jobs.EnqueuePromptAsync(id, request.Content.Trim(), request.Attachments); }
            catch (ArgumentException exception) { return Results.BadRequest(new { error = exception.Message }); }
            catch (InvalidOperationException exception) { return Results.Conflict(new { error = exception.Message }); }
            catch (KeyNotFoundException) { return Results.NotFound(new { error = "Task not found." }); }
            return Results.Accepted();
        });

        api.MapPost("/conversations/{id:guid}/commands", async (Guid id, RunCommandRequest request, WebStateStore store, AgentJobService jobs) =>
        {
            if (string.IsNullOrWhiteSpace(request.Command) || !request.Command.TrimStart().StartsWith('/'))
                return Results.BadRequest(new { error = "Enter a StemCode slash command such as /help." });
            if (request.Command.Length > 20_000) return Results.BadRequest(new { error = "The command is too long." });
            if (!await store.ExistsAsync(id)) return Results.NotFound(new { error = "Task not found." });
            if (await RequireSetupAsync(store) is { } setup) return setup;
            try { await jobs.EnqueueCommandAsync(id, request.Command.Trim()); }
            catch (ArgumentException exception) { return Results.BadRequest(new { error = exception.Message }); }
            catch (InvalidOperationException exception) { return Results.Conflict(new { error = exception.Message }); }
            catch (KeyNotFoundException) { return Results.NotFound(new { error = "Task not found." }); }
            return Results.Accepted();
        });

        api.MapPost("/conversations/{id:guid}/stop", async (Guid id, AgentJobService jobs) =>
            await jobs.StopConversationAsync(id) ? Results.Accepted() : Results.Conflict(new { error = "No task is currently running." }));

        api.MapPost("/conversations/{id:guid}/interactions", async (Guid id, ResolveInteractionRequest request, AgentJobService jobs) =>
        {
            if (string.IsNullOrWhiteSpace(request.RequestId))
                return Results.BadRequest(new { error = "Request id is required." });
            if (request.Text?.Length > 100_000) return Results.BadRequest(new { error = "The answer is too long." });
            return await jobs.ResolveInteractionAsync(id, request)
                ? Results.Accepted()
                : Results.NotFound(new { error = "That question is no longer waiting for an answer." });
        });

        api.MapDelete("/conversations/{id:guid}", async (Guid id, WebStateStore store, AgentJobService jobs) =>
        {
            if (!await store.ExistsAsync(id)) return Results.NotFound(new { error = "Task not found." });
            await jobs.ForgetAsync(id);
            await store.DeleteConversationAsync(id);
            return Results.NoContent();
        });

        api.MapGet("/conversations/{id:guid}/events", StreamEventsAsync);
        api.MapGet("/health", () => Results.Ok(new { status = "ok", service = "StemCode.Web", version = typeof(ApiEndpoints).Assembly.GetName().Version?.ToString() }));
    }

    private static IReadOnlyList<AgentProfileInfo> ListProfiles(string? workspace) =>
        StemCodeAgentProfiles.List(workspace).Where(profile => !profile.IsSubagent).ToArray();

    private static async Task<IResult?> RequireSetupAsync(WebStateStore store) =>
        (await store.GetPublicSettingsAsync()).OnboardingComplete
            ? null
            : Results.Conflict(new { error = "Complete provider setup in Settings first." });

    private static string DescribeDiscoveryFailure(Exception exception) => exception switch
    {
        TaskCanceledException => "The provider did not answer in time while listing models.",
        HttpRequestException http when http.StatusCode is { } code => $"The provider rejected the model list request ({(int)code} {code}). Check the API key and base URL.",
        HttpRequestException => $"Could not reach the provider: {exception.Message}",
        _ => exception.Message
    };

    /// <summary>
    /// Streams a conversation to the browser over Server-Sent Events. Snapshot
    /// requests that arrive together are coalesced into one, and streamed answer
    /// text is sent as appended deltas rather than the full text every time.
    /// </summary>
    private static async Task StreamEventsAsync(Guid id, HttpContext context, WebStateStore store, AgentJobService jobs, CancellationToken cancellationToken)
    {
        if (!await store.ExistsAsync(id))
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        context.Response.Headers.ContentType = "text/event-stream";
        context.Response.Headers.CacheControl = "no-cache, no-transform";
        context.Response.Headers["X-Accel-Buffering"] = "no";
        context.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpResponseBodyFeature>()?.DisableBuffering();
        using WebNotificationSubscription subscription = jobs.Subscribe(id);
        var reader = subscription.Reader;
        // Length of streamed text this client already has, per event. Cleared by a
        // snapshot, after which the next delta resends the text from the start.
        Dictionary<long, int> sentLengths = [];

        try
        {
            await context.Response.WriteAsync("retry: 3000\n\n", cancellationToken);
            if (!await SendSnapshotAsync()) return;

            while (!cancellationToken.IsCancellationRequested)
            {
                using CancellationTokenSource idle = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                idle.CancelAfter(TimeSpan.FromSeconds(20));
                bool available;
                try { available = await reader.WaitToReadAsync(idle.Token); }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    await context.Response.Body.WriteAsync(KeepAlive, cancellationToken);
                    await context.Response.Body.FlushAsync(cancellationToken);
                    continue;
                }
                if (!available) break;

                // Let a burst of streamed tokens accumulate before writing.
                await Task.Delay(40, cancellationToken);
                bool snapshot = false;
                Dictionary<long, string> deltas = [];
                while (reader.TryRead(out WebStreamNotification? notification))
                {
                    if (notification.Kind == "assistant-delta") deltas[notification.Sequence] = notification.Content ?? string.Empty;
                    else snapshot = true;
                }

                if (snapshot)
                {
                    // The snapshot already carries the latest streamed text.
                    if (!await SendSnapshotAsync()) break;
                    continue;
                }

                foreach ((long sequence, string text) in deltas)
                {
                    int start = sentLengths.TryGetValue(sequence, out int sent) && sent <= text.Length ? sent : 0;
                    string payload = JsonSerializer.Serialize(new { sequence, start, text = text[start..] }, Json);
                    await context.Response.WriteAsync($"event: assistant-delta\ndata: {payload}\n\n", cancellationToken);
                    sentLengths[sequence] = text.Length;
                }
                await context.Response.Body.FlushAsync(cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (IOException) { /* the browser disconnected */ }

        async Task<bool> SendSnapshotAsync()
        {
            byte[]? payload = await store.GetConversationJsonAsync(id);
            if (payload is null) return false;
            sentLengths.Clear();
            await context.Response.WriteAsync("event: snapshot\ndata: ", cancellationToken);
            await context.Response.Body.WriteAsync(payload, cancellationToken);
            await context.Response.WriteAsync("\n\n", cancellationToken);
            await context.Response.Body.FlushAsync(cancellationToken);
            return true;
        }
    }
}
