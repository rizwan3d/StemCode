# StemCode Web

`StemCode.Web` is the server-hosted C# interface for running StemCode from a browser. It provides ChatGPT-style conversations, server workspace selection, provider onboarding and settings, profiles, reasoning, streamed activity, tool results, plans, the complete StemCode slash-command catalog, cancellation, file/image attachments, interactive approvals and questions, session export, and persistent background jobs.

The browser command picker reads the same command catalog used by the CLI and VS Code extension. Type `/` or select the slash button to search it. Commands that need a selection or text response render an inline prompt in the transcript; the same mechanism is used for per-tool permission approvals and agent questions. Auto-approval remains optional.

Attach up to 10 files (20 MB total) to a normal prompt, by picker, drag and drop, or pasting images from the clipboard. Images are sent to multimodal providers as native image attachments, and recognized text formats are also exposed to the agent as text. Conversations can be renamed, pinned, archived, or deleted from the top toolbar.

## API transport

For OpenAI or OpenAI-compatible providers, choose **Automatic detection**, **Responses API**, or **Chat Completions API** in provider settings. If automatic detection rejects both endpoints, confirm the supported transport in the inline selection prompt to retry the current provider request. Cancelling stops the interaction. Check your provider's base URL and supported API if the retry still fails.

See [API transport selection and retry behavior](documentation.md#openai-api-transport) for the cache, fallback rules, and troubleshooting.

## Organizing tasks

- **Folders**: create one with the folder button in the sidebar, then drag tasks onto it (or choose a folder in Chat controls). Deleting a folder keeps its tasks and moves them out of it.
- **Tags**: add tags in Chat controls. Tag chips at the top of the sidebar filter the list, and the search box accepts `tag:name` alongside ordinary words.
- **Export, import, clone**: the **⋯** task menu in the top bar offers Markdown, plain text, and JSON exports and Clone task. A JSON export can be imported from the sidebar; it opens in the exported workspace when this server allows it, otherwise in the currently selected one. Cloning copies the transcript into a new task. Imported and cloned tasks start a new agent session, because provider sessions are not portable.

## Instructions and prompts

- **Custom instructions** (Settings → Personalization) apply to every task. **Task instructions** (Chat controls) apply to one task. StemCode sends them with the first prompt of a session and again only when they change; the SDK has no hook that appends to StemCode's base system prompt, so they travel with the prompt instead.
- **Saved prompts** (Settings → Prompts) appear at the top of the `/` picker. Choosing one inserts its text; `{{workspace}}`, `{{date}}`, and `{{clipboard}}` are filled in at that moment. Use the arrow keys and Enter or Tab to choose from the picker.

## Responses

Code blocks are syntax-highlighted and have a copy button. Each response shows its time and offers Copy, Read aloud (browser speech synthesis), and thumbs up/down ratings. A thumbs-down asks for an optional reason, which is stored with the response and included in JSON exports. The last response offers **Retry**, which sends the last prompt again as a new turn (attachments are not resent). **Edit** on a prompt puts it back in the composer to change and send as a new turn; earlier turns stay in the agent's context. A usage line under each response shows elapsed time and estimated tokens, and Chat controls shows totals for the task.

Agent activity follows the VS Code extension's layout. Each tool call is one line naming what it did and to what (Read, Edit, Create, Run, Search, and so on, with workspace-relative paths); expand it for details. File edits show a line-numbered diff with added and removed counts and a copy button, shell commands show the command and its output, and file reads show the numbered lines that were read. The agent's plan is a checklist that updates in place, and a turn that changed files ends with a list of those files and their line counts. While a task runs, the last line of the transcript says what the agent is doing and for how long.

## Composer

Type `@` to search the workspace's files and insert a path (build output, dependencies, and VCS folders are skipped). ↑ and ↓ step through the prompts you sent from this browser. While a task is working you can keep typing: Enter queues the prompt, and queued prompts are sent one at a time when the task finishes. Queued prompts can be edited or removed; if a turn is stopped or fails, the queue pauses until you send the next prompt or clear it. The queue lives in the open tab. Esc in the composer, or the Stop button, stops the running task.

## Workspace panel: source control, commands, and MCP

When the workspace is a git repository, a branch pill next to the workspace name shows the current branch, the commits ahead of and behind its upstream, and the number of changed files. Clicking it, or the Source Control button at the right of the top bar (Ctrl+Shift+G), opens the workspace panel; the Commands and MCP buttons beside it open those tabs directly. On screens at least 1100 px wide the panel docks beside the chat: you can resize it by dragging its left edge, and it stays open across reloads. On smaller screens it slides over the chat, and clicking outside it or pressing Esc closes it. Task actions (pin, rename, archive, clone, export, delete) are in the **⋯** menu in the top bar.

- **Source Control** follows VS Code's layout. The branch button opens a picker: type to filter branches, press Enter to switch, or create a new branch from the current commit. The sync button changes with the branch's state: **Publish** for a branch with no upstream, **Pull**, **Push** or **Sync** (pull, then push) when the branch is behind or ahead, and **Fetch** when it is up to date. The ⋯ menu has fetch, pull (fast-forward only), push, stage all and unstage all. Write the message in the box at the top and press Ctrl/⌘+Enter or **Commit**. If nothing is staged, **Commit all** stages and commits every change. **Amend** adds the staged changes to the last commit, and **Ask StemCode** has the agent write the message and commit. Changes are grouped into merge conflicts (marked `!`, with a **Resolve** button that asks the agent to fix them), staged changes and changes. Click a file to see its diff inline. Its row has actions to mention the file in the chat and to stage, unstage or discard it; discarding asks for confirmation first. Git errors such as a rejected push stay visible at the top of the panel until you dismiss them. The status refreshes after each agent turn, when the browser tab regains focus, and every 20 seconds. Collapsible **History** and **StemCode** sections hold recent commits and StemCode's own git options: `/autocommit`, `/undo`, `/redo`, `/rewind`, `/worktree` and an agent review. Git runs on the server without a terminal, so it never prompts for credentials: remotes must authenticate with SSH keys or a credential helper available to the server user. File actions are limited to paths inside the workspace.
- **Commands** lists every StemCode command by group (Git, MCP & tools, Model & agent, Session, Permissions, Diagnostics), plus the workspace's custom commands from `.stemcode/commands`. Run sends the command to the current task (starting one if needed); commands with simple choices, such as `/autocommit [on|off|status]`, get a button per choice; commands that need an argument are inserted into the composer. Custom commands and MCP prompts (`/mcp__server__prompt`) also appear in the `/` picker and run as agent turns, as in the CLI.
- **MCP** edits the `mcpServers` section of `agent-profile.json`, in the workspace's `.stemcode/` folder or the server user's file, and keeps every other setting in the file. Add stdio servers (command, arguments, environment, working directory) or HTTP servers (URL, bearer-token variable, headers), set tool approval and filters, and enable, disable, or remove servers. Environment and header values are never sent back to the browser; they show as `********` and are kept unless replaced. Changes apply from each task's next prompt. **Live status** runs `/mcp` in the current task. A stdio server runs as the server's user, so only people trusted with the server should have access to this page.

## Interface preferences

Settings → Interface is stored per browser: send with Enter or Ctrl/⌘+Enter, chat width, text size, read-aloud voice, code wrapping, usage details, and desktop notifications when a background tab's task finishes or needs input. The microphone button dictates into the composer where the browser supports the Web Speech API. Press Ctrl/⌘+/ for the keyboard shortcut list.

markdown-it and highlight.js are served from the app itself (`wwwroot/lib`, pinned versions with Subresource Integrity), so the page needs no CDN and works on air-gapped servers.

## Docker Compose

Create the host directory that will contain the repositories exposed to StemCode, then start the service:

```bash
mkdir -p workspaces
export STEMCODE_WEB_PASSWORD='choose-a-long-random-password'
docker compose up -d --build
```

Open `http://localhost:8080` and sign in with any username plus the password above. Compose publishes the port on `127.0.0.1` only; set `STEMCODE_WEB_BIND=0.0.0.0` to listen on all interfaces, and put TLS in front first. The first visit opens provider onboarding. Provider secrets are encrypted at rest in the `stemcode-data` volume using persisted ASP.NET Core Data Protection keys.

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

Settings and conversations are persisted in `StemCode.Web/data` by default (a relative `STEMCODE_WEB_DATA` is resolved against the content root, not `bin/`). Set `STEMCODE_WEB_DATA` to move that state elsewhere. The folder holds the Data Protection keys and encrypted API key, so it is excluded from git and the Docker build context. Each conversation is stored in its own file under `data/conversations/`; a `conversations.json` from earlier versions is migrated automatically on first start. A file that cannot be parsed is renamed to `*.corrupt-<timestamp>` and left for recovery instead of being overwritten.

## Background behavior

Each conversation has its own queue, so its prompts run in order while different conversations run in parallel, up to `STEMCODE_WEB_MAX_CONCURRENT_TASKS` (default: the larger of 4 and the CPU count). A task waiting for an answer in the browser releases its slot, so it cannot hold up other conversations. The server refuses a new prompt while a task is still working; the browser queues it instead (see Composer). Live agent runtimes (with their MCP and language servers) are disposed after `STEMCODE_WEB_RUNTIME_IDLE_MINUTES` (default 30) without use; the next prompt resumes the same StemCode session. If a session cannot be resumed, a new one starts and the transcript notes it. Browser updates use Server-Sent Events, so closing or refreshing the tab does not cancel work. A task is cancelled only with the Stop button or when the service itself stops. Docker Compose uses `restart: unless-stopped` and persists conversations; an in-flight provider turn is marked interrupted after a process restart because provider streams cannot be resumed safely.

Auto-approval enables fully unattended tool execution. With it disabled, permission requests remain visible in the conversation until a browser answers them; the server job waits without losing its session. Use auto-approval only with trusted, narrowly mounted repositories. The container runs as a non-root user, drops Linux capabilities, and sets `no-new-privileges`.

`STEMCODE_WEB_PASSWORD` enables HTTP Basic authentication and is required by the Compose file. After 10 wrong passwords from one address, that address is refused for 5 minutes. Put the service behind TLS (for example, a reverse proxy) before exposing it outside a private network. If the variable is omitted when running directly, the app logs a warning and serves without authentication for loopback development.

## Connection to StemCode

StemCode Web drives the same agent as the CLI through the StemCode SDK. Each conversation is pinned to its workspace: the SDK scopes every call to it, so the workspace's `.stemcode/agent-profile.json` (permission rules, tools, MCP servers, memory), git detection, MCP server working directories, and exports resolve that workspace rather than the server's own directory. The server user's `agent-profile.json` (under `$HOME/.config/StemCode` on Linux, `%APPDATA%\StemCode` on Windows) applies too, exactly as in the CLI. The Docker image sets `HOME=/data/home`, so StemCode's sessions, user settings, and logs persist in the data volume and tasks can be resumed after the container restarts.

- **Providers**: OpenAI and OpenAI-compatible providers can use the Chat Completions or the Responses API (Settings → Provider → API). StemCode streams answers token by token over the Responses API; over Chat Completions each answer appears when the model call finishes.
- **Profiles**: the profile picker lists StemCode's built-in profiles plus any the selected workspace defines.
- **Commands**: the `/` picker and the Commands tab list the CLI's slash commands except those that only make sense in a terminal (`/exit`, `/copy`, `/update`, `/setup-sandbox`, `/onboard`, `/provider`, `/export`); the server rejects those with an explanation.
- **Container tooling**: the image includes `git` (with `safe.directory` set so mounted repositories owned by another user work), `ripgrep`, and `ssh`. It does not include language SDKs; build or derive an image with the toolchains your repositories need if the agent should build and test them. Set `GIT_AUTHOR_NAME` / `GIT_AUTHOR_EMAIL` for commits the agent makes. The container user (UID 10001) needs write access to the mounted workspaces.

## Configuration reference

| Variable | Default | Purpose |
| --- | --- | --- |
| `STEMCODE_WEB_PASSWORD` | none | Enables HTTP Basic authentication. |
| `STEMCODE_WEB_DATA` | `data` | Settings, keys, and conversations. |
| `STEMCODE_WORKSPACE_ROOTS` | `/workspaces` (container) | Directories the picker may open; separate several with `;`. |
| `STEMCODE_WEB_MAX_CONCURRENT_TASKS` | max(4, CPUs) | Tasks running at once across all conversations. |
| `STEMCODE_WEB_RUNTIME_IDLE_MINUTES` | 30 | Idle time before a conversation's agent runtime is released. |
| `STEMCODE_WEB_TRUST_FORWARDED_HEADERS` | false | Honour `X-Forwarded-*` from a reverse proxy you control. |
| `STEMCODE_WEB_HEALTH_URL` | derived | URL probed by `--health-check` (defaults to the local HTTP port). |

## HTTP API

The page uses a JSON API under `/api`. Scripts may call it too: send the Basic credentials, and add the header `X-StemCode-Request: 1` to every request that is not a GET. The server refuses state-changing requests without it, which blocks cross-site request forgery. `GET /api/health` needs no authentication.
