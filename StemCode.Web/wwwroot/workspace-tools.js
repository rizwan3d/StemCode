// Workspace tools panel: the StemCode command catalog, git for the selected
// workspace, and MCP servers from StemCode's agent-profile.json files.
// Uses app.js globals ($, $$, api, state, toast, escapeHtml, sendPrompt) and
// tools.js diff rendering (parseUnifiedDiffText, renderDiffFile).
"use strict";

const tools = { tab: "commands", commands: null, commandsWorkspace: null, git: null, gitBusy: false, openDiffs: new Map(), mcp: null, mcpEditing: null };
const CATEGORY_ORDER = ["Custom", "Git", "MCP & tools", "Model & agent", "Session", "Permissions", "Diagnostics"];
const toolsOpen = () => !$("#tools-panel").classList.contains("hidden");
const toolsWorkspace = () => state.active?.workspace || state.workspace || null;
const query = params => Object.entries(params).filter(([, value]) => value !== undefined && value !== null).map(([key, value]) => `${key}=${encodeURIComponent(value)}`).join("&");

function openTools(tab = tools.tab) {
  $("#tools-panel").classList.remove("hidden");
  if (typeof closeControls === "function") closeControls();
  selectToolsTab(tab);
}
function closeTools() { $("#tools-panel").classList.add("hidden") }
function selectToolsTab(tab) {
  tools.tab = tab;
  $$("[data-tools-tab]").forEach(button => { const active = button.dataset.toolsTab === tab; button.classList.toggle("active", active); button.setAttribute("aria-selected", String(active)) });
  $$("[data-tools-pane]").forEach(pane => pane.classList.toggle("hidden", pane.dataset.toolsPane !== tab));
  refreshWorkspaceTools();
}
/** Called by app.js when the workspace or task changes. */
function refreshWorkspaceTools() {
  const workspace = toolsWorkspace();
  if (!toolsOpen()) { if (workspace && tools.commandsWorkspace !== workspace) fetchCommands(workspace).catch(() => { }); return }
  $("#tools-subtitle").textContent = workspace || "Select a workspace";
  $("#tools-subtitle").title = workspace || "";
  if (tools.tab === "commands") loadCommands();
  else if (tools.tab === "git") loadGit();
  else loadMcp();
}

// ---- Running StemCode commands -------------------------------------------------

/** Sends a slash command (or a prompt) to the current task, starting one when needed. */
function runInTask(text) {
  if (!toolsWorkspace()) { toast("Select a workspace first"); openWorkspace(); return }
  if (!state.workspace) state.workspace = toolsWorkspace();
  state.followOutput = true;
  sendPrompt(text);
}
function insertIntoComposer(text) {
  const prompt = $("#prompt");
  prompt.value = text; resizePrompt(); saveDraft(); updateComposerState();
  prompt.focus(); prompt.setSelectionRange(text.length, text.length);
  if (innerWidth < 900) closeTools();
}
/** Simple word choices from a usage string, e.g. "/autocommit [on|off|status]". */
function commandChoices(usage) {
  const match = /^\/\S+\s+\[([a-z][a-z-]*(?:\|[a-z][a-z-]*)+)\]$/.exec(String(usage || "").trim());
  return match ? match[1].split("|") : [];
}

// ---- Commands ------------------------------------------------------------------

async function fetchCommands(workspace) {
  const commands = (await api(`/commands?${query({ workspace })}`)).commands;
  tools.commands = commands; tools.commandsWorkspace = workspace;
  return commands;
}
/** Workspace custom commands for the composer's / picker (empty until loaded). */
function workspaceCustomCommands() {
  return tools.commandsWorkspace && tools.commandsWorkspace === toolsWorkspace() ? (tools.commands || []).filter(command => command.source === "custom") : [];
}
async function loadCommands() {
  const workspace = toolsWorkspace();
  if (!tools.commands || tools.commandsWorkspace !== workspace) {
    $("#tools-command-list").innerHTML = '<div class="tools-empty">Loading commands…</div>';
    try { await fetchCommands(workspace) }
    catch (error) { $("#tools-command-list").innerHTML = `<div class="tools-empty">${escapeHtml(error.message)}</div>`; return }
  }
  renderCommands();
}
function renderCommands() {
  const filter = $("#tools-command-search").value.trim().replace(/^\//, "").toLowerCase();
  const matches = (tools.commands || []).filter(command => !filter || command.commandName.toLowerCase().includes(filter) || command.description.toLowerCase().includes(filter) || command.category.toLowerCase().includes(filter));
  const groups = new Map();
  for (const command of matches) { if (!groups.has(command.category)) groups.set(command.category, []); groups.get(command.category).push(command) }
  const ordered = [...groups.keys()].sort((a, b) => (CATEGORY_ORDER.indexOf(a) + 1 || 99) - (CATEGORY_ORDER.indexOf(b) + 1 || 99));
  $("#tools-command-list").innerHTML = ordered.map(category => `<div class="tools-section-title">${escapeHtml(category)}</div>${groups.get(category).map(renderCommandRow).join("")}`).join("")
    || '<div class="tools-empty">No matching commands</div>';
}
function renderCommandRow(command) {
  const name = `/${command.commandName}`;
  const choices = commandChoices(command.usage);
  const chips = choices.map(choice => `<button type="button" class="tag-chip" data-run-command="${escapeHtml(`${name} ${choice}`)}">${escapeHtml(choice)}</button>`).join("");
  const primary = command.requiresArgument
    ? `<button type="button" class="secondary-button" data-insert-command="${escapeHtml(`${name} `)}">Insert</button>`
    : `<button type="button" class="secondary-button" data-run-command="${escapeHtml(name)}">Run</button>`;
  return `<div class="tools-command"><div class="tools-command-text" data-insert-command="${escapeHtml(command.requiresArgument || choices.length ? `${name} ` : name)}" title="Insert into the composer"><strong>${escapeHtml(name)}${command.source === "custom" ? ' <span class="tools-badge">custom</span>' : ""}</strong><span>${escapeHtml(command.description)}</span><code>${escapeHtml(command.usage)}</code>${chips ? `<div class="tools-chips">${chips}</div>` : ""}</div>${primary}</div>`;
}

// ---- Git -------------------------------------------------------------------------

async function loadGit({ quiet = false } = {}) {
  const pane = $("#tools-git");
  const workspace = toolsWorkspace();
  if (!workspace) { pane.innerHTML = '<div class="tools-empty">Select a workspace to see its git status.</div>'; return }
  if (!quiet && !tools.git) pane.innerHTML = '<div class="tools-empty">Reading git status…</div>';
  try { tools.git = await api(`/git/status?${query({ workspace })}`); tools.gitWorkspace = workspace }
  catch (error) { pane.innerHTML = `<div class="tools-empty">${escapeHtml(error.message)}</div>`; return }
  renderGit();
}
const STATUS_LABELS = { M: "Modified", A: "Added", D: "Deleted", R: "Renamed", C: "Copied", U: "Conflict", "?": "Untracked", T: "Type changed" };
function renderGit() {
  const pane = $("#tools-git"); const git = tools.git;
  if (!git) return;
  const stemcode = `<div class="tools-card"><div class="tools-card-title">StemCode git options</div>
    <div class="tools-row"><span>Auto-commit AI changes</span><div class="tools-chips"><button type="button" class="tag-chip" data-run-command="/autocommit status">Status</button><button type="button" class="tag-chip" data-run-command="/autocommit on">On</button><button type="button" class="tag-chip" data-run-command="/autocommit off">Off</button></div></div>
    <div class="tools-row"><span>File edits</span><div class="tools-chips"><button type="button" class="tag-chip" data-run-command="/undo">Undo</button><button type="button" class="tag-chip" data-run-command="/redo">Redo</button><button type="button" class="tag-chip" data-insert-command="/rewind ">Rewind…</button></div></div>
    <div class="tools-row"><span>Worktrees</span><div class="tools-chips"><button type="button" class="tag-chip" data-run-command="/worktree">List</button><button type="button" class="tag-chip" data-insert-command="/worktree ">More…</button></div></div>
    <div class="tools-row"><span>Ask StemCode</span><div class="tools-chips"><button type="button" class="tag-chip" data-agent-prompt="review">Review changes</button><button type="button" class="tag-chip" data-agent-prompt="commit">Write commit</button></div></div></div>`;
  if (!git.isRepository) {
    pane.innerHTML = `<div class="tools-card"><p class="tools-note">${escapeHtml(git.message || "This workspace is not a git repository.")}</p>${git.gitAvailable ? '<button type="button" class="primary-button" data-git-action="init">Initialize repository</button>' : ""}</div>${git.gitAvailable ? stemcode : ""}`;
    return;
  }
  const staged = git.changes.filter(change => change.staged);
  const unstaged = git.changes.filter(change => change.unstaged || change.untracked);
  const branchOptions = (git.branches.length ? git.branches : [git.branch || "HEAD"]).map(name => `<option value="${escapeHtml(name)}" ${name === git.branch ? "selected" : ""}>${escapeHtml(name)}</option>`).join("");
  const sync = git.upstream ? `<small title="Upstream ${escapeHtml(git.upstream)}">↑${git.ahead} ↓${git.behind}</small>` : '<small title="No upstream branch">no upstream</small>';
  const busy = tools.gitBusy ? "disabled" : "";
  pane.innerHTML = `
    <div class="tools-card git-head">
      <label class="git-branch"><span>Branch</span><select id="git-branch-select" ${busy} aria-label="Switch branch">${git.branch ? "" : '<option selected>(detached HEAD)</option>'}${branchOptions}</select>${sync}</label>
      <div class="tools-chips">
        <button type="button" class="tag-chip" data-git-action="new-branch" ${busy}>New branch</button>
        <button type="button" class="tag-chip" data-git-action="fetch" ${busy}>Fetch</button>
        <button type="button" class="tag-chip" data-git-action="pull" ${busy}>Pull</button>
        <button type="button" class="tag-chip" data-git-action="push" ${busy}>Push</button>
        <button type="button" class="tag-chip" data-git-action="refresh" ${busy}>Refresh</button>
      </div>
    </div>
    ${gitSection("Staged changes", staged, true)}
    ${gitSection("Changes", unstaged, false)}
    ${!git.changes.length ? '<div class="tools-empty">Working tree clean.</div>' : ""}
    <form class="tools-card git-commit" id="git-commit-form">
      <textarea id="git-commit-message" rows="3" maxlength="10000" placeholder="Commit message" aria-label="Commit message">${escapeHtml(tools.commitDraft || "")}</textarea>
      <div class="git-commit-options"><label><input type="checkbox" id="git-stage-all" ${!staged.length && unstaged.length ? "checked" : ""}> Stage all changes</label><label><input type="checkbox" id="git-amend"> Amend last commit</label></div>
      <button type="submit" class="primary-button" ${busy}>Commit${staged.length ? ` ${staged.length} file${staged.length === 1 ? "" : "s"}` : ""}</button>
    </form>
    ${stemcode}
    ${git.log.length ? `<div class="tools-section-title">Recent commits</div><ol class="git-log">${git.log.map(commit => `<li title="${escapeHtml(commit.hash)}"><code>${escapeHtml(commit.shortHash)}</code><span>${escapeHtml(commit.subject)}</span><small>${escapeHtml(commit.author)} · ${escapeHtml(commit.when)}</small></li>`).join("")}</ol>` : ""}`;
  for (const [key, diff] of tools.openDiffs) { const slot = pane.querySelector(`[data-diff-slot="${CSS.escape(key)}"]`); if (slot) slot.innerHTML = diff }
}
function gitSection(title, changes, staged) {
  if (!changes.length) return "";
  const bulk = staged ? `<button type="button" class="tag-chip" data-git-action="unstage-all">Unstage all</button>` : `<button type="button" class="tag-chip" data-git-action="stage-all">Stage all</button>`;
  return `<div class="tools-section-title git-section-title"><span>${title} <small>${changes.length}</small></span>${bulk}</div><ul class="git-changes">${changes.map(change => gitRow(change, staged)).join("")}</ul>`;
}
function gitRow(change, staged) {
  const code = staged ? change.index : change.untracked ? "?" : change.workTree;
  const key = `${staged ? "s" : "w"}:${change.path}`;
  const slash = change.path.lastIndexOf("/");
  const path = escapeHtml(change.path);
  const actions = staged
    ? `<button type="button" data-git-file="unstage" data-path="${path}" title="Unstage" aria-label="Unstage ${path}">−</button>`
    : `<button type="button" data-git-file="discard" data-path="${path}" data-untracked="${change.untracked}" title="${change.untracked ? "Delete untracked file" : "Discard changes"}" aria-label="Discard ${path}">↺</button><button type="button" data-git-file="stage" data-path="${path}" title="Stage" aria-label="Stage ${path}">+</button>`;
  return `<li><div class="git-change ${tools.openDiffs.has(key) ? "open" : ""}"><button type="button" class="git-change-name" data-git-diff="${escapeHtml(key)}" data-path="${path}" data-staged="${staged}" title="${STATUS_LABELS[code] || code} · ${path}${change.originalPath ? ` (from ${escapeHtml(change.originalPath)})` : ""}"><span class="git-status git-status-${code === "?" ? "u" : code.toLowerCase()}">${escapeHtml(code === "?" ? "U" : code)}</span><span class="git-file">${escapeHtml(change.path.slice(slash + 1))}</span><span class="git-dir">${escapeHtml(slash > 0 ? change.path.slice(0, slash) : "")}</span></button><span class="git-file-actions">${actions}</span></div><div data-diff-slot="${escapeHtml(key)}"></div></li>`;
}
async function toggleGitDiff(button) {
  const key = button.dataset.gitDiff;
  if (tools.openDiffs.has(key)) { tools.openDiffs.delete(key); renderGit(); return }
  try {
    const { diff } = await api(`/git/diff?${query({ workspace: tools.gitWorkspace, path: button.dataset.path, staged: button.dataset.staged })}`);
    const files = parseUnifiedDiffText(diff);
    for (const file of files) { file.added = file.lines.filter(line => line.type === "add").length; file.removed = file.lines.filter(line => line.type === "del").length; if (/^new file/m.test(diff)) file.operation = "add" }
    tools.openDiffs.set(key, files.length ? files.map(renderDiffFile).join("") : `<div class="tools-note">${escapeHtml(diff.trim() || "No textual differences (binary file or mode change).")}</div>`);
    renderGit();
  } catch (error) { toast(error.message) }
}
async function gitPost(action, body, success) {
  tools.gitBusy = true; renderGit();
  try {
    const result = await api(`/git/${action}`, { method: "POST", body: JSON.stringify({ workspace: tools.gitWorkspace, ...body }) });
    if (success) toast(typeof success === "function" ? success(result) : success);
    return result;
  } catch (error) { toast(error.message.split("\n").slice(-3).join(" ")); return null }
  finally { tools.gitBusy = false; tools.openDiffs.clear(); await loadGit({ quiet: true }) }
}
async function runGitAction(action) {
  switch (action) {
    case "refresh": tools.openDiffs.clear(); return loadGit();
    case "init": return gitPost("init", {}, "Initialized a git repository");
    case "fetch": return gitPost("fetch", {}, "Fetched from remotes");
    case "pull": return gitPost("pull", {}, result => firstLine(result?.output) || "Pulled");
    case "push": return gitPost("push", {}, "Pushed");
    case "stage-all": return gitPost("stage", { paths: null });
    case "unstage-all": return gitPost("unstage", { paths: null });
    case "new-branch": {
      const name = window.prompt("New branch name (created from the current commit)");
      if (name?.trim()) return gitPost("branch", { name: name.trim(), create: true }, `Switched to new branch ${name.trim()}`);
      return;
    }
  }
}
async function runGitFileAction(button) {
  const path = button.dataset.path;
  const action = button.dataset.gitFile;
  if (action === "discard") {
    const untracked = button.dataset.untracked === "true";
    if (!window.confirm(untracked ? `Delete the untracked file “${path}”? This cannot be undone.` : `Discard all changes to “${path}”? This cannot be undone.`)) return;
  }
  await gitPost(action, { paths: [path] });
}
async function commitGit(event) {
  event.preventDefault();
  const message = $("#git-commit-message").value.trim();
  const amend = $("#git-amend").checked;
  if (!message && !amend) { toast("Enter a commit message"); $("#git-commit-message").focus(); return }
  tools.commitDraft = message;
  const result = await gitPost("commit", { message, stageAll: $("#git-stage-all").checked, amend }, result => firstLine(result?.output) || "Committed");
  if (result) tools.commitDraft = "";
  renderGit();
}
function firstLine(text) { return String(text || "").split("\n").find(line => line.trim()) || "" }
const AGENT_PROMPTS = {
  review: "Review the current uncommitted git changes in this workspace. Report bugs and risks first, then suggest improvements.",
  commit: "Look at the staged git changes in this workspace (git diff --cached; if nothing is staged, the working-tree changes) and commit them with a concise commit message that follows this repository's existing conventions. Do not push."
};

// ---- MCP -------------------------------------------------------------------------

async function loadMcp() {
  const pane = $("#tools-mcp");
  if (!tools.mcp) pane.innerHTML = '<div class="tools-empty">Reading MCP configuration…</div>';
  try { tools.mcp = await api(`/mcp?${query({ workspace: toolsWorkspace() })}`) }
  catch (error) { pane.innerHTML = `<div class="tools-empty">${escapeHtml(error.message)}</div>`; return }
  renderMcp();
}
function renderMcp() {
  const pane = $("#tools-mcp"); const mcp = tools.mcp;
  if (!mcp) return;
  if (tools.mcpEditing) { pane.innerHTML = renderMcpEditor(tools.mcpEditing); wireMcpEditor(); return }
  const servers = mcp.servers.map(server => {
    const summary = server.transport === "http" ? server.config.url : [server.config.command, ...(server.config.args || [])].join(" ");
    return `<div class="tools-card mcp-server ${server.enabled ? "" : "disabled"}">
      <div class="mcp-server-head"><strong>${escapeHtml(server.name)}</strong><span class="tools-badge">${server.scope === "workspace" ? "Workspace" : "User"}</span><span class="tools-badge">${server.transport}</span>
        <label class="mcp-toggle" title="${server.enabled ? "Disable" : "Enable"} ${escapeHtml(server.name)}"><input type="checkbox" role="switch" data-mcp-toggle="${escapeHtml(server.name)}" data-scope="${server.scope}" ${server.enabled ? "checked" : ""}></label></div>
      <code class="mcp-summary" title="${escapeHtml(summary)}">${escapeHtml(summary)}</code>
      ${server.overridden ? '<small class="tools-note">Overridden by a workspace entry with the same name.</small>' : ""}
      <div class="tools-chips"><button type="button" class="tag-chip" data-mcp-edit="${escapeHtml(server.name)}" data-scope="${server.scope}">Edit</button><button type="button" class="tag-chip danger" data-mcp-delete="${escapeHtml(server.name)}" data-scope="${server.scope}">Remove</button></div>
    </div>`;
  }).join("");
  pane.innerHTML = `
    <p class="tools-note">Servers from StemCode's <code>agent-profile.json</code>. Workspace entries override user entries with the same name. Changes apply from each task's next prompt.</p>
    <div class="tools-chips"><button type="button" class="primary-button" data-mcp-add>Add server</button><button type="button" class="tag-chip" data-run-command="/mcp">Live status (/mcp)</button><button type="button" class="tag-chip" data-run-command="/reload">Reload</button></div>
    ${servers || '<div class="tools-empty">No MCP servers are configured yet.</div>'}
    <div class="tools-paths"><small title="${escapeHtml(mcp.userPath)}">User: ${escapeHtml(mcp.userPath)}</small>${mcp.workspacePath ? `<small title="${escapeHtml(mcp.workspacePath)}">Workspace: ${escapeHtml(mcp.workspacePath)}</small>` : ""}</div>`;
}
const linesOf = value => String(value || "").split(/\r?\n/).map(line => line.trim()).filter(Boolean);
const listOf = value => String(value || "").split(/[,\n]/).map(item => item.trim()).filter(Boolean);
const pairsText = map => Object.entries(map || {}).map(([key, value]) => `${key}=${value}`).join("\n");
function pairsOf(text, label) {
  const result = {};
  for (const line of linesOf(text)) {
    const index = line.indexOf("=");
    if (index <= 0) throw new Error(`${label}: write each entry as NAME=value`);
    result[line.slice(0, index).trim()] = line.slice(index + 1).trim();
  }
  return result;
}
function renderMcpEditor(editing) {
  const config = editing.config || {};
  const http = editing.transport === "http";
  const field = (label, id, value, attrs = "", hint = "") => `<label>${label}<input id="${id}" value="${escapeHtml(value ?? "")}" ${attrs}>${hint ? `<small>${hint}</small>` : ""}</label>`;
  const area = (label, id, value, hint = "") => `<label>${label}<textarea id="${id}" rows="3" spellcheck="false">${escapeHtml(value ?? "")}</textarea>${hint ? `<small>${hint}</small>` : ""}</label>`;
  const hasWorkspace = !!tools.mcp.workspacePath;
  return `<form class="mcp-editor" id="mcp-editor">
    <div class="tools-card-title">${editing.originalName ? `Edit ${escapeHtml(editing.originalName)}` : "Add MCP server"}</div>
    ${field("Name", "mcp-name", editing.name, 'required maxlength="64" pattern="[A-Za-z0-9._\\-]+" placeholder="context7"')}
    <label>Saved in<select id="mcp-scope" ${editing.originalName ? "disabled" : ""}>${hasWorkspace ? `<option value="workspace" ${editing.scope === "workspace" ? "selected" : ""}>This workspace (.stemcode/agent-profile.json)</option>` : ""}<option value="user" ${editing.scope === "user" || !hasWorkspace ? "selected" : ""}>Server user (all workspaces)</option></select></label>
    <div class="mcp-transport" role="radiogroup" aria-label="Transport"><label><input type="radio" name="mcp-transport" value="stdio" ${http ? "" : "checked"}> Local command (stdio)</label><label><input type="radio" name="mcp-transport" value="http" ${http ? "checked" : ""}> Remote URL (HTTP)</label></div>
    <div class="mcp-fields ${http ? "hidden" : ""}" data-transport="stdio">
      ${field("Command", "mcp-command", config.command, 'placeholder="npx"', "Runs on the StemCode server, as the server's user.")}
      ${area("Arguments", "mcp-args", (config.args || []).join("\n"), "One argument per line.")}
      ${area("Environment", "mcp-env", pairsText(config.env), "NAME=value per line. Saved values show as ******** and are kept unless you replace them.")}
      ${field("Working directory", "mcp-cwd", config.cwd, 'placeholder="Workspace root"')}
    </div>
    <div class="mcp-fields ${http ? "" : "hidden"}" data-transport="http">
      ${field("URL", "mcp-url", config.url, 'type="url" placeholder="https://example.com/mcp"')}
      ${field("Bearer token variable", "mcp-bearer", config.bearerTokenEnvVar, 'placeholder="GITHUB_TOKEN"', "Name of a server environment variable that holds the token.")}
      ${area("Headers", "mcp-headers", pairsText(config.httpHeaders), "Header=value per line.")}
    </div>
    <details class="mcp-advanced"><summary>Advanced</summary>
      <label>Tool approval<select id="mcp-approval"><option value="">Ask before each call (default)</option><option value="prompt" ${config.defaultToolsApprovalMode === "prompt" ? "selected" : ""}>Ask before each call</option><option value="auto" ${config.defaultToolsApprovalMode === "auto" ? "selected" : ""}>Run without asking</option></select></label>
      ${field("Only these tools", "mcp-enabled-tools", (config.enabledTools || []).join(", "), 'placeholder="All tools"', "Comma-separated tool names.")}
      ${field("Hide these tools", "mcp-disabled-tools", (config.disabledTools || []).join(", "))}
      <div class="mcp-row">${field("Startup timeout (s)", "mcp-startup", config.startupTimeoutSeconds, 'type="number" min="1" max="600"')}${field("Tool timeout (s)", "mcp-tool-timeout", config.toolTimeoutSeconds, 'type="number" min="1" max="3600"')}</div>
      <label class="check-label"><input type="checkbox" id="mcp-required" ${config.required ? "checked" : ""}> Required: fail the session if this server cannot start</label>
    </details>
    <label class="check-label"><input type="checkbox" id="mcp-enabled" ${config.enabled === false ? "" : "checked"}> Enabled</label>
    <div class="mcp-editor-actions"><span id="mcp-status"></span><button type="button" class="secondary-button" id="mcp-cancel">Cancel</button><button type="submit" class="primary-button">Save</button></div>
  </form>`;
}
function wireMcpEditor() {
  $$('input[name="mcp-transport"]').forEach(radio => radio.onchange = () => $$(".mcp-fields").forEach(group => group.classList.toggle("hidden", group.dataset.transport !== radio.value)));
  $("#mcp-cancel").onclick = () => { tools.mcpEditing = null; renderMcp() };
  $("#mcp-editor").onsubmit = saveMcpServer;
  $("#mcp-name").focus();
}
function editMcp(name, scope) {
  const server = name ? tools.mcp.servers.find(item => item.name === name && item.scope === scope) : null;
  tools.mcpEditing = server
    ? { originalName: server.name, name: server.name, scope: server.scope, transport: server.transport, config: structuredClone(server.config) }
    : { originalName: null, name: "", scope: tools.mcp.workspacePath ? "workspace" : "user", transport: "stdio", config: {} };
  renderMcp();
}
function readMcpForm() {
  const editing = tools.mcpEditing;
  const http = $('input[name="mcp-transport"]:checked').value === "http";
  // Start from the stored entry so settings this form does not show (tools, envVars, ...) are kept.
  const config = { ...(editing.config || {}) };
  for (const key of ["command", "args", "env", "cwd", "url", "bearerTokenEnvVar", "httpHeaders", "defaultToolsApprovalMode", "enabledTools", "disabledTools", "startupTimeoutSeconds", "toolTimeoutSeconds", "required", "enabled"]) delete config[key];
  if (http) {
    config.url = $("#mcp-url").value.trim();
    if ($("#mcp-bearer").value.trim()) config.bearerTokenEnvVar = $("#mcp-bearer").value.trim();
    const headers = pairsOf($("#mcp-headers").value, "Headers"); if (Object.keys(headers).length) config.httpHeaders = headers;
    delete config.envVars;
  } else {
    config.command = $("#mcp-command").value.trim();
    const args = linesOf($("#mcp-args").value); if (args.length) config.args = args;
    const env = pairsOf($("#mcp-env").value, "Environment"); if (Object.keys(env).length) config.env = env;
    if ($("#mcp-cwd").value.trim()) config.cwd = $("#mcp-cwd").value.trim();
    delete config.envHttpHeaders;
  }
  if ($("#mcp-approval").value) config.defaultToolsApprovalMode = $("#mcp-approval").value;
  const enabledTools = listOf($("#mcp-enabled-tools").value); if (enabledTools.length) config.enabledTools = enabledTools;
  const disabledTools = listOf($("#mcp-disabled-tools").value); if (disabledTools.length) config.disabledTools = disabledTools;
  if ($("#mcp-startup").value) config.startupTimeoutSeconds = Number($("#mcp-startup").value);
  if ($("#mcp-tool-timeout").value) config.toolTimeoutSeconds = Number($("#mcp-tool-timeout").value);
  if ($("#mcp-required").checked) config.required = true;
  if (!$("#mcp-enabled").checked) config.enabled = false;
  return { name: $("#mcp-name").value.trim(), scope: $("#mcp-scope").value, config };
}
async function saveMcpServer(event) {
  event.preventDefault();
  let form;
  try { form = readMcpForm() } catch (error) { $("#mcp-status").textContent = error.message; return }
  $("#mcp-status").textContent = "Saving…";
  const scope = tools.mcpEditing.originalName ? tools.mcpEditing.scope : form.scope;
  try {
    await api(`/mcp/${encodeURIComponent(form.name)}`, { method: "PUT", body: JSON.stringify({ scope, workspace: toolsWorkspace(), config: form.config, previousName: tools.mcpEditing.originalName }) });
    tools.mcpEditing = null; toast(`Saved MCP server ${form.name}`); await loadMcp();
  } catch (error) { $("#mcp-status").textContent = error.message }
}
async function toggleMcp(input) {
  const server = tools.mcp.servers.find(item => item.name === input.dataset.mcpToggle && item.scope === input.dataset.scope);
  if (!server) return;
  const config = { ...server.config };
  if (input.checked) delete config.enabled; else config.enabled = false;
  try {
    await api(`/mcp/${encodeURIComponent(server.name)}`, { method: "PUT", body: JSON.stringify({ scope: server.scope, workspace: toolsWorkspace(), config }) });
    toast(`${server.name} ${input.checked ? "enabled" : "disabled"}`); await loadMcp();
  } catch (error) { input.checked = !input.checked; toast(error.message) }
}
async function deleteMcp(name, scope) {
  if (!window.confirm(`Remove the MCP server “${name}” from the ${scope} configuration?`)) return;
  try { await api(`/mcp/${encodeURIComponent(name)}?${query({ scope, workspace: toolsWorkspace() })}`, { method: "DELETE" }); toast(`Removed ${name}`); await loadMcp() }
  catch (error) { toast(error.message) }
}

// ---- Wiring --------------------------------------------------------------------------

(function wireWorkspaceTools() {
  $("#tools-button").onclick = () => toolsOpen() ? closeTools() : openTools();
  $("#tools-close").onclick = closeTools;
  $$("[data-tools-tab]").forEach(button => button.onclick = () => selectToolsTab(button.dataset.toolsTab));
  $("#tools-command-search").oninput = renderCommands;
  const panel = $("#tools-panel");
  panel.addEventListener("click", event => {
    const target = event.target.closest("button, [data-insert-command]");
    if (!target || target.disabled) return;
    if (target.dataset.runCommand) { runInTask(target.dataset.runCommand); return }
    if (target.dataset.insertCommand) { insertIntoComposer(target.dataset.insertCommand); return }
    if (target.dataset.agentPrompt) { runInTask(AGENT_PROMPTS[target.dataset.agentPrompt]); return }
    if (target.dataset.gitAction) { runGitAction(target.dataset.gitAction); return }
    if (target.dataset.gitFile) { runGitFileAction(target); return }
    if (target.dataset.gitDiff) { toggleGitDiff(target); return }
    if ("mcpAdd" in target.dataset) { editMcp(null); return }
    if (target.dataset.mcpEdit) { editMcp(target.dataset.mcpEdit, target.dataset.scope); return }
    if (target.dataset.mcpDelete) { deleteMcp(target.dataset.mcpDelete, target.dataset.scope); return }
    const copy = target.closest(".tool-copy[data-copy-text]"); if (copy) copyText(copy.dataset.copyText, "Copied to clipboard");
  });
  panel.addEventListener("change", event => {
    if (event.target.id === "git-branch-select" && event.target.value !== tools.git?.branch) gitPost("branch", { name: event.target.value, create: false }, `Switched to ${event.target.value}`);
    else if (event.target.dataset.mcpToggle) toggleMcp(event.target);
  });
  panel.addEventListener("submit", event => { if (event.target.id === "git-commit-form") commitGit(event) });
  panel.addEventListener("input", event => { if (event.target.id === "git-commit-message") tools.commitDraft = event.target.value });
  document.addEventListener("keydown", event => {
    if ((event.ctrlKey || event.metaKey) && event.shiftKey && event.key.toLowerCase() === "g") { event.preventDefault(); toolsOpen() && tools.tab === "git" ? closeTools() : openTools("git"); return }
    if (event.key === "Escape" && toolsOpen() && !event.target.closest?.("#composer-form")) { if (tools.mcpEditing) { tools.mcpEditing = null; renderMcp() } else closeTools() }
  });
  // Refresh git after a turn finishes: the agent may have changed files.
  let lastStatus = null;
  setInterval(() => {
    const status = state.active?.status;
    if (toolsOpen() && tools.tab === "git" && lastStatus && BUSY.includes(lastStatus) && !BUSY.includes(status) && !tools.gitBusy) loadGit({ quiet: true });
    lastStatus = status;
  }, 1500);
})();
