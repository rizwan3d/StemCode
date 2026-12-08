using System.Text.Json;
using StemCode.Application.Commands;
using StemCode.Application.Exceptions;
using StemCode.Domain.Models;

namespace StemCode.Web;

public static class ApiEndpoints
{
    public static void MapStemCodeApi(this WebApplication app)
    {
        RouteGroupBuilder api = app.MapGroup("/api");

        api.MapGet("/bootstrap", async (WebStateStore store, WorkspaceBrowser browser) => Results.Ok(new
        {
            settings = await store.GetPublicSettingsAsync(),
            providers = Enum.GetValues<ProviderKind>().Select(kind => new ProviderOption(
                kind.ToString(), kind.ToDisplayName(), kind is not ProviderKind.Ollama and not ProviderKind.LmStudio,
                kind.GetManagedBaseUrl())),
            profiles = new[] { "build", "plan", "review", "explore", "general" },
            commands = ReplCommandCatalog.All,
            roots = browser.Roots,
            conversations = await store.ListConversationsAsync(),
            folders = await store.ListFoldersAsync(),
            prompts = await store.ListPromptsAsync(),
            tags = await store.ListTagsAsync()
        }));

        api.MapPut("/settings", async (SaveSettingsRequest request, WebStateStore store) =>
        {
            if (string.IsNullOrWhiteSpace(request.Provider) || string.IsNullOrWhiteSpace(request.Model))
                return Results.BadRequest(new { error = "Provider and model are required." });
            if (!Enum.TryParse<ProviderKind>(request.Provider, true, out _))
                return Results.BadRequest(new { error = "Unsupported provider." });
            try { return Results.Ok(await store.SaveSettingsAsync(request)); }
            catch (ArgumentException exception) { return Results.BadRequest(new { error = exception.Message }); }
        });

        api.MapGet("/models", async (WebModelDiscoveryService discovery, CancellationToken cancellationToken) =>
        {
            try { return Results.Ok(await discovery.RefreshAsync(cancellationToken)); }
            catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or HttpRequestException or JsonException or ModelProviderException)
            { return Results.Json(new { error = exception.Message }, statusCode: StatusCodes.Status502BadGateway); }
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

        api.MapPost("/workspaces", (CreateDirectoryRequest request, WorkspaceBrowser browser) =>
        {
            try { return Results.Ok(browser.CreateDirectory(request.Path, request.Name)); }
            catch (Exception exception) when (exception is UnauthorizedAccessException or IOException or ArgumentException)
            { return Results.BadRequest(new { error = exception.Message }); }
        });

        api.MapPost("/conversations", async (CreateConversationRequest request, WorkspaceBrowser browser, WebStateStore store) =>
        {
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
            await store.GetConversationAsync(id) is { } conversation ? Results.Ok(conversation) : Results.NotFound());

        api.MapPatch("/conversations/{id:guid}", async (Guid id, UpdateConversationRequest request, WebStateStore store) =>
        {
            if (request.Title is not null && string.IsNullOrWhiteSpace(request.Title)) return Results.BadRequest(new { error = "Title is required." });
            if (request.Title?.Trim().Length > 100) return Results.BadRequest(new { error = "Title may not exceed 100 characters." });
            if (request is { Title: null, Pinned: null, Archived: null, FolderId: null, Tags: null, Instructions: null })
                return Results.BadRequest(new { error = "No conversation changes were supplied." });
            try { return Results.Ok(await store.UpdateConversationAsync(id, request)); }
            catch (KeyNotFoundException) { return Results.NotFound(); }
            catch (ArgumentException exception) { return Results.BadRequest(new { error = exception.Message }); }
        });

        api.MapGet("/conversations/{id:guid}/export", async (Guid id, string? format, WebStateStore store) =>
        {
            if (await store.GetConversationAsync(id) is not { } conversation) return Results.NotFound();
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
            try { source = await httpRequest.ReadFromJsonAsync<WebConversation>(new JsonSerializerOptions(JsonSerializerDefaults.Web)); }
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
            return Results.Ok(await store.ImportConversationAsync(source, target));
        });

        api.MapPost("/conversations/{id:guid}/clone", async (Guid id, WebStateStore store) =>
            await store.GetConversationAsync(id) is { } conversation
                ? Results.Ok(await store.ImportConversationAsync(conversation, conversation.Workspace, " (copy)"))
                : Results.NotFound());

        api.MapPost("/conversations/{id:guid}/retry", async (Guid id, WebStateStore store, AgentJobService jobs) =>
        {
            if (await store.GetConversationAsync(id) is not { } conversation) return Results.NotFound();
            if (conversation.Status is "queued" or "running" or "waiting-input" || jobs.IsActive(id))
                return Results.Conflict(new { error = "Wait for the current task to finish before retrying." });
            return await jobs.RetryAsync(id)
                ? Results.Accepted()
                : Results.BadRequest(new { error = "There is no prompt to retry." });
        });

        api.MapPatch("/conversations/{id:guid}/events/{sequence:long}", async (Guid id, long sequence, RateEventRequest request, WebStateStore store, AgentJobService jobs) =>
        {
            try
            {
                WebEvent item = await store.RateEventAsync(id, sequence, request);
                jobs.NotifyChanged(id);
                return Results.Ok(item);
            }
            catch (KeyNotFoundException) { return Results.NotFound(); }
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
            catch (KeyNotFoundException) { return Results.NotFound(); }
            catch (ArgumentException exception) { return Results.BadRequest(new { error = exception.Message }); }
        });
        api.MapDelete("/folders/{id:guid}", async (Guid id, WebStateStore store) =>
            await store.DeleteFolderAsync(id) ? Results.NoContent() : Results.NotFound());

        api.MapGet("/prompts", async (WebStateStore store) => Results.Ok(await store.ListPromptsAsync()));
        api.MapPost("/prompts", async (SavePromptRequest request, WebStateStore store) =>
        {
            try { return Results.Ok(await store.SavePromptAsync(null, request)); }
            catch (ArgumentException exception) { return Results.BadRequest(new { error = exception.Message }); }
        });
        api.MapPut("/prompts/{id:guid}", async (Guid id, SavePromptRequest request, WebStateStore store) =>
        {
            try { return Results.Ok(await store.SavePromptAsync(id, request)); }
            catch (KeyNotFoundException) { return Results.NotFound(); }
            catch (ArgumentException exception) { return Results.BadRequest(new { error = exception.Message }); }
        });
        api.MapDelete("/prompts/{id:guid}", async (Guid id, WebStateStore store) =>
            await store.DeletePromptAsync(id) ? Results.NoContent() : Results.NotFound());

        api.MapPost("/conversations/{id:guid}/messages", async (Guid id, SendMessageRequest request, WebStateStore store, AgentJobService jobs) =>
        {
            if (string.IsNullOrWhiteSpace(request.Content)) return Results.BadRequest(new { error = "Message is required." });
            if (await store.GetConversationAsync(id) is null) return Results.NotFound();
            PublicSettings settings = await store.GetPublicSettingsAsync();
            if (!settings.OnboardingComplete) return Results.Conflict(new { error = "Complete provider setup first." });
            try { await jobs.EnqueuePromptAsync(id, request.Content.Trim(), request.Attachments); }
            catch (ArgumentException exception) { return Results.BadRequest(new { error = exception.Message }); }
            return Results.Accepted();
        });

        api.MapPost("/conversations/{id:guid}/commands", async (Guid id, RunCommandRequest request, WebStateStore store, AgentJobService jobs) =>
        {
            if (string.IsNullOrWhiteSpace(request.Command) || !request.Command.TrimStart().StartsWith('/'))
                return Results.BadRequest(new { error = "Enter a StemCode slash command such as /help." });
            if (await store.GetConversationAsync(id) is null) return Results.NotFound();
            await jobs.EnqueueCommandAsync(id, request.Command.Trim());
            return Results.Accepted();
        });

        api.MapPost("/conversations/{id:guid}/stop", (Guid id, AgentJobService jobs) =>
            jobs.Stop(id) ? Results.Accepted() : Results.Conflict(new { error = "No task is currently running." }));

        api.MapPost("/conversations/{id:guid}/interactions", async (Guid id, ResolveInteractionRequest request, AgentJobService jobs) =>
        {
            if (string.IsNullOrWhiteSpace(request.RequestId))
                return Results.BadRequest(new { error = "Request id is required." });
            return await jobs.ResolveInteractionAsync(id, request)
                ? Results.Accepted()
                : Results.NotFound(new { error = "That interaction is no longer pending." });
        });

        api.MapDelete("/conversations/{id:guid}", async (Guid id, WebStateStore store, AgentJobService jobs) =>
        {
            await jobs.ForgetAsync(id);
            await store.DeleteConversationAsync(id);
            return Results.NoContent();
        });

        api.MapGet("/conversations/{id:guid}/events", StreamEventsAsync);
        api.MapGet("/health", () => Results.Ok(new { status = "ok", service = "StemCode.Web" }));
    }

    private static async Task StreamEventsAsync(Guid id, HttpContext context, WebStateStore store, AgentJobService jobs, CancellationToken cancellationToken)
    {
        context.Response.Headers.ContentType = "text/event-stream";
        context.Response.Headers.CacheControl = "no-cache, no-transform";
        context.Response.Headers.Connection = "keep-alive";
        context.Response.Headers["X-Accel-Buffering"] = "no";
        await context.Response.StartAsync(cancellationToken);
        using WebNotificationSubscription subscription = jobs.Subscribe(id);
        var reader = subscription.Reader;

        async Task SendSnapshotAsync()
        {
            if (await store.GetConversationAsync(id) is not { } conversation) return;
            string payload = JsonSerializer.Serialize(conversation, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            await context.Response.WriteAsync($"id: {conversation.NextSequence - 1}\nevent: snapshot\ndata: {payload}\n\n", cancellationToken);
            await context.Response.Body.FlushAsync(cancellationToken);
        }

        await SendSnapshotAsync();
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                bool changed = await reader.WaitToReadAsync(cancellationToken).AsTask()
                    .WaitAsync(TimeSpan.FromSeconds(20), cancellationToken);
                if (!changed) break;
                while (reader.TryRead(out WebStreamNotification? notification))
                {
                    if (notification.Kind == "assistant-delta")
                    {
                        string payload = JsonSerializer.Serialize(new
                        {
                            sequence = notification.Sequence,
                            content = notification.Content ?? string.Empty
                        }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
                        await context.Response.WriteAsync($"event: assistant-delta\ndata: {payload}\n\n", cancellationToken);
                        await context.Response.Body.FlushAsync(cancellationToken);
                    }
                    else
                    {
                        await SendSnapshotAsync();
                    }
                }
            }
            catch (TimeoutException)
            {
                await context.Response.WriteAsync(": keep-alive\n\n", cancellationToken);
                await context.Response.Body.FlushAsync(cancellationToken);
            }
        }
    }
}
