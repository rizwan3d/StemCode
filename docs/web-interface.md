# StemCode Web

`StemCode.Web` is the server-hosted C# interface for running StemCode from a browser. It provides ChatGPT-style conversations, server workspace selection, provider onboarding and settings, profiles, reasoning, streamed activity, tool results, plans, the complete StemCode slash-command catalog, cancellation, file/image attachments, interactive approvals and questions, session export, and persistent background jobs.

The browser command picker reads the same command catalog used by the CLI and VS Code extension. Type `/` or select the slash button to search it. Commands that need a selection or text response render an inline prompt in the transcript; the same mechanism is used for per-tool permission approvals and agent questions. Auto-approval remains optional.

Attach up to 10 files (20 MB total) to a normal prompt, by picker, drag and drop, or pasting images from the clipboard. Images are sent to multimodal providers as native image attachments, and recognized text formats are also exposed to the agent as text. Conversations can be renamed, pinned, archived, or deleted from the top toolbar.

## Organizing tasks

- **Folders**: create one with the folder button in the sidebar, then drag tasks onto it (or choose a folder in Chat controls). Deleting a folder keeps its tasks and moves them out of it.
- **Tags**: add tags in Chat controls. Tag chips at the top of the sidebar filter the list, and the search box accepts `tag:name` alongside ordinary words.
- **Export, import, clone**: the export button offers Markdown, plain text, and JSON. A JSON export can be imported from the sidebar; it opens in the exported workspace when this server allows it, otherwise in the currently selected one. Cloning copies the transcript into a new task. Imported and cloned tasks start a new agent session, because provider sessions are not portable.

## Instructions and prompts

- **Custom instructions** (Settings → Personalization) apply to every task. **Task instructions** (Chat controls) apply to one task. StemCode sends them with the first prompt of a session and again only when they change; the SDK has no hook that appends to StemCode's base system prompt, so they travel with the prompt instead.
- **Saved prompts** (Settings → Prompts) appear at the top of the `/` picker. Choosing one inserts its text; `{{workspace}}`, `{{date}}`, and `{{clipboard}}` are filled in at that moment. Use the arrow keys and Enter or Tab to choose from the picker.

## Responses

Code blocks are syntax-highlighted and have a copy button. Each response shows its time and offers Copy, Read aloud (browser speech synthesis), and thumbs up/down ratings. A thumbs-down asks for an optional reason, which is stored with the response and included in JSON exports. The last response offers **Retry**, which sends the last prompt again as a new turn (attachments are not resent). **Edit** on a prompt, or ↑ in an empty composer, puts that prompt back in the composer to change and send as a new turn; earlier turns stay in the agent's context. A usage line under each response shows elapsed time and estimated tokens, and Chat controls shows totals for the task.

## Interface preferences

Settings → Interface is stored per browser: send with Enter or Ctrl/⌘+Enter, chat width, text size, read-aloud voice, code wrapping, usage details, and desktop notifications when a background tab's task finishes or needs input. The microphone button dictates into the composer where the browser supports the Web Speech API. Press Ctrl/⌘+/ for the keyboard shortcut list.

Highlighting loads highlight.js from jsDelivr with Subresource Integrity, as markdown-it already does. Without network access to the CDN the page still works, without highlighting.

## Docker Compose

Create the host directory that will contain the repositories exposed to StemCode, then start the service:

```bash
mkdir -p workspaces
export STEMCODE_WEB_PASSWORD='choose-a-long-random-password'
docker compose up -d --build
```

Open `http://localhost:8080` and sign in with any username plus the password above. The first visit opens provider onboarding. Provider secrets are encrypted at rest in the `stemcode-data` volume using persisted ASP.NET Core Data Protection keys.

To expose a different server directory or port:

```bash
STEMCODE_WEB_PASSWORD='choose-a-long-random-password' STEMCODE_WORKSPACES=/srv/source STEMCODE_WEB_PORT=8088 docker compose up -d --build
```

The host path is mounted at `/workspaces` inside the container. The directory picker is restricted to `STEMCODE_WORKSPACE_ROOTS`; use a semicolon-separated list when running the app outside Docker.

The composer model picker shows the provider configured in Settings. Opening it calls the configured provider's model-discovery API with the encrypted, server-side credential and lists the returned models without creating an agent session. The catalog and selected model are persisted for later visits. Selecting a model in the composer saves it as the active model for subsequent tasks; the picker is disabled while a task is queued or running.

## Run from source

```powershell
$env:STEMCODE_WORKSPACE_ROOTS = "F:\Projects"
$env:STEMCODE_WEB_PASSWORD = "choose-a-long-random-password"
dotnet run --project StemCode.Web/StemCode.Web.csproj
```

Settings and conversations are persisted in `StemCode.Web/data` by default. Set `STEMCODE_WEB_DATA` to move that state elsewhere.

## Background behavior

Prompts enter a server-side channel and are executed by hosted workers. Browser updates use Server-Sent Events, so closing or refreshing the tab does not cancel work. A task is cancelled only with the Stop button or when the service itself stops. Docker Compose uses `restart: unless-stopped` and persists conversations; an in-flight provider turn is marked interrupted after a process restart because provider streams cannot be resumed safely.

Auto-approval enables fully unattended tool execution. With it disabled, permission requests remain visible in the conversation until a browser answers them; the server job waits without losing its session. Use auto-approval only with trusted, narrowly mounted repositories. The container runs as a non-root user, drops Linux capabilities, and sets `no-new-privileges`.

`STEMCODE_WEB_PASSWORD` enables HTTP Basic authentication and is required by the Compose file. Put the service behind TLS (for example, a reverse proxy) before exposing it outside a private network. If the variable is omitted when running directly, the app logs a warning and serves without authentication for loopback development.
