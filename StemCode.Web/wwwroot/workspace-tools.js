// Workspace panel: source control for the selected workspace, the StemCode
// command catalog, and MCP servers from StemCode's agent-profile.json files.
// On wide screens the panel docks beside the chat (resizable); on narrow ones
// it slides over it. Uses app.js globals ($, $$, api, state, toast, escapeHtml,
// sendPrompt, shortPath, toggleMenu) and tools.js diff rendering
// (parseUnifiedDiffText, renderDiffFile).
"use strict";

const TOOLS_PREFS_KEY = "stemcode.workspacePanel";
const toolsPrefs = (() => { try { return JSON.parse(localStorage.getItem(TOOLS_PREFS_KEY)) || {} } catch { return {} } })();
const saveToolsPrefs = () => localStorage.setItem(TOOLS_PREFS_KEY, JSON.stringify(toolsPrefs));

const tools = {
  tab: ["git", "commands", "mcp"].includes(toolsPrefs.tab) ? toolsPrefs.tab : "git",
  commands: null, commandsWorkspace: null,
  git: null, gitWorkspace: null, gitBusy: null, gitError: null, gitRequest: 0,
  openDiffs: new Map(), commitDraft: "", amend: false,
  branchPicker: null, collapsed: new Set(toolsPrefs.collapsed || ["history", "stemcode"]),
  mcp: null, mcpEditing: null
};
const TAB_TITLES = { git: "Source Control", commands: "Commands", mcp: "MCP servers" };
const CATEGORY_ORDER = ["Custom", "Git", "MCP & tools", "Model & agent", "Session", "Permissions", "Diagnostics"];
const DOCK_MIN_WIDTH = 1100;
const toolsOpen = () => !$("#tools-panel").classList.contains("hidden");
const toolsDocked = () => innerWidth >= DOCK_MIN_WIDTH;
const toolsWorkspace = () => state.active?.workspace || state.workspace || null;
const query = params => Object.entries(params).filter(([, value]) => value !== undefined && value !== null).map(([key, value]) => `${key}=${encodeURIComponent(value)}`).join("&");
const plural = (count, word) => `${count} ${word}${count === 1 ? "" : "s"}`;
const ICONS = {
  plus: '<svg viewBox="0 0 24 24"><path d="M12 5v14M5 12h14"/></svg>',
  minus: '<svg viewBox="0 0 24 24"><path d="M5 12h14"/></svg>',
  discard: '<svg viewBox="0 0 24 24"><path d="M9 14 4 9l5-5"/><path d="M4 9h10.5a5.5 5.5 0 0 1 0 11H11"/></svg>',
  mention: '<svg viewBox="0 0 24 24"><circle cx="12" cy="12" r="4"/><path d="M16 8v5a3 3 0 0 0 6 0v-1a10 10 0 1 0-4 8"/></svg>',
  refresh: '<svg viewBox="0 0 24 24"><path d="M20 11a8 8 0 0 0-14.9-4M4 4v4h4m-4 5a8 8 0 0 0 14.9 4M20 20v-4h-4"/></svg>',
  more: '<svg viewBox="0 0 24 24"><circle cx="5" cy="12" r="1.3"/><circle cx="12" cy="12" r="1.3"/><circle cx="19" cy="12" r="1.3"/></svg>',
  branch: '<svg viewBox="0 0 24 24"><circle cx="6" cy="5" r="2"/><circle cx="6" cy="19" r="2"/><circle cx="18" cy="8" r="2"/><path d="M6 7v10m12-7c0 4-6 4-11.5 7.5"/></svg>',
  chevron: '<svg viewBox="0 0 24 24"><path d="m8 10 4 4 4-4"/></svg>',
  sync: '<svg viewBox="0 0 24 24"><path d="M7 4v12m0 0-3-3m3 3 3-3M17 20V8m0 0-3 3m3-3 3 3"/></svg>',
  cloud: '<svg viewBox="0 0 24 24"><path d="M7 18a4.5 4.5 0 0 1-.5-9A6 6 0 0 1 18 9.5a4 4 0 0 1-.5 8.5H7Z"/><path d="m9.5 13.5 2.5-2.5 2.5 2.5M12 11v6"/></svg>',
  check: '<svg viewBox="0 0 24 24"><path d="m5 12 5 5 9-10"/></svg>',
  spark: '<svg viewBox="0 0 24 24"><path d="m12 3 1.4 4.1 4.1 1.4-4.1 1.4L12 14l-1.4-4.1-4.1-1.4 4.1-1.4L12 3Z"/><path d="m18.5 14 .8 2.2 2.2.8-2.2.8-.8 2.2-.8-2.2-2.2-.8 2.2-.8.8-2.2Z"/></svg>',
  caret: '<svg viewBox="0 0 24 24"><path d="m9 6 6 6-6 6"/></svg>',
  plug: '<svg viewBox="0 0 24 24"><path d="M9 3v5m6-5v5M6 8h12v3a6 6 0 0 1-12 0V8Zm6 9v4"/></svg>'
};

// ---- Panel ---------------------------------------------------------------------

function openTools(tab = tools.tab, { focus = true } = {}) {
  if (typeof closeControls === "function") closeControls();
  $("#tools-panel").classList.remove("hidden");
  toolsPrefs.open = true; saveToolsPrefs();
  applyToolsLayout();
  selectToolsTab(tab);
  if (focus && tab === "commands") setTimeout(() => $("#tools-command-search").focus(), 0);
}
function closeTools() {
  if (!toolsOpen()) return;
  $("#tools-panel").classList.add("hidden");
  $("#scm-menu").classList.add("hidden");
  toolsPrefs.open = false; saveToolsPrefs();
  applyToolsLayout();
}
function toggleTools(tab) { toolsOpen() && tools.tab === tab ? closeTools() : openTools(tab) }
function applyToolsLayout() {
  const open = toolsOpen();
  $(".shell").classList.toggle("tools-docked", open && toolsDocked());
  $(".shell").style.setProperty("--tools-width", `${toolsPrefs.width || 400}px`);
  $$("[data-open-tools]").forEach(button => {
    const active = open && button.dataset.openTools === tools.tab;
    button.classList.toggle("active", active); button.setAttribute("aria-pressed", String(active));
  });
}
function selectToolsTab(tab) {
  tools.tab = tab; toolsPrefs.tab = tab; saveToolsPrefs();
  $$("[data-tools-tab]").forEach(button => { const active = button.dataset.toolsTab === tab; button.classList.toggle("active", active); button.setAttribute("aria-selected", String(active)); button.tabIndex = active ? 0 : -1 });
  $$("[data-tools-pane]").forEach(pane => pane.classList.toggle("hidden", pane.dataset.toolsPane !== tab));
  $("#tools-title").textContent = TAB_TITLES[tab];
  applyToolsLayout();
  refreshWorkspaceTools();
}
/** Called by app.js when the workspace or task changes. */
function refreshWorkspaceTools() {
  const workspace = toolsWorkspace();
  if (workspace && tools.commandsWorkspace !== workspace && !(toolsOpen() && tools.tab === "commands")) fetchCommands(workspace).catch(() => { });
  if (tools.gitWorkspace !== workspace) { tools.git = null; tools.openDiffs.clear(); tools.branchPicker = null; tools.gitError = null; renderScmIndicators() }
  if (!toolsOpen() || tools.tab !== "git") loadGit({ quiet: true });
  if (!toolsOpen()) return;
  $("#tools-subtitle").textContent = workspace ? shortPath(workspace) : "Select a workspace";
  $("#tools-subtitle").title = workspace || "";
  if (tools.tab === "commands") loadCommands();
  else if (tools.tab === "git") loadGit();
  else loadMcp();
}
/** Re-renders a pane without losing the focused field, its caret, or the scroll position. */
function renderPreserving(pane, html) {
  const active = document.activeElement;
  const id = pane.contains(active) ? active.id : "";
  const selection = id && typeof active.selectionStart === "number" ? [active.selectionStart, active.selectionEnd] : null;
  const scroll = pane.scrollTop;
  pane.innerHTML = html;
  pane.scrollTop = scroll;
  if (!id) return;
  const next = document.getElementById(id);
  if (!next) return;
  next.focus({ preventScroll: true });
  if (selection) try { next.setSelectionRange(...selection) } catch { }
}

/** In-app confirmation dialog; resolves true when confirmed. */
function confirmAction(title, text, confirmLabel = "Confirm") {
  const modal = $("#confirm-modal");
  $("#confirm-title").textContent = title; $("#confirm-text").textContent = text; $("#confirm-ok").textContent = confirmLabel;
  const returnFocus = document.activeElement;
  modal.classList.remove("hidden");
  $("#confirm-cancel").focus();
  return new Promise(resolve => {
    const finish = value => { modal.classList.add("hidden"); modal.onkeydown = modal.onclick = $("#confirm-ok").onclick = $("#confirm-cancel").onclick = null; returnFocus?.focus?.(); resolve(value) };
    $("#confirm-ok").onclick = () => finish(true);
    $("#confirm-cancel").onclick = () => finish(false);
    modal.onclick = event => { if (event.target === modal) finish(false) };
    modal.onkeydown = event => { if (event.key === "Escape") { event.stopPropagation(); finish(false) } };
  });
}

// ---- Running StemCode commands -------------------------------------------------

/** Sends a slash command (or a prompt) to the current task, starting one when needed. */
function runInTask(text) {
  if (!toolsWorkspace()) { toast("Select a workspace first"); openWorkspace(); return }
  if (!state.workspace) state.workspace = toolsWorkspace();
  state.followOutput = true;
  sendPrompt(text);
  if (!toolsDocked()) closeTools();
}
function insertIntoComposer(text, { append = false } = {}) {
  const prompt = $("#prompt");
  prompt.value = append && prompt.value.trim() ? `${prompt.value.replace(/\s*$/, " ")}${text}` : text;
  resizePrompt(); saveDraft(); updateComposerState();
  prompt.focus(); prompt.setSelectionRange(prompt.value.length, prompt.value.length);
  if (!toolsDocked()) closeTools();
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
  $("#tools-command-list").innerHTML = ordered.map(category => `<div class="tools-section-title">${escapeHtml(category)} <small>${groups.get(category).length}</small></div>${groups.get(category).map(renderCommandRow).join("")}`).join("")
    || `<div class="tools-empty">No commands match “${escapeHtml(filter)}”.</div>`;
}
function renderCommandRow(command) {
  const name = `/${command.commandName}`;
  const choices = commandChoices(command.usage);
  const chips = choices.map(choice => `<button type="button" class="tag-chip" data-run-command="${escapeHtml(`${name} ${choice}`)}">${escapeHtml(choice)}</button>`).join("");
  const primary = command.requiresArgument
    ? `<button type="button" class="secondary-button" data-insert-command="${escapeHtml(`${name} `)}" title="Insert into the composer to add arguments">Insert</button>`
    : `<button type="button" class="secondary-button" data-run-command="${escapeHtml(name)}" title="Run in the current task">Run</button>`;
  return `<div class="tools-command"><div class="tools-command-text" data-insert-command="${escapeHtml(command.requiresArgument || choices.length ? `${name} ` : name)}" title="Insert into the composer"><strong>${escapeHtml(name)}${command.source === "custom" ? ' <span class="tools-badge">custom</span>' : ""}</strong><span>${escapeHtml(command.description)}</span><code>${escapeHtml(command.usage)}</code>${chips ? `<div class="tools-chips">${chips}</div>` : ""}</div>${primary}</div>`;
}

// ---- Source control ----------------------------------------------------------------

async function loadGit({ quiet = false } = {}) {
  const workspace = toolsWorkspace();
  const pane = $("#tools-git");
  if (!workspace) { tools.git = null; tools.gitWorkspace = null; renderScmIndicators(); pane.innerHTML = scmEmpty("No workspace selected", "Choose a workspace to see its changes, branches and history.", '<button type="button" class="primary-button" data-workspace-open>Select workspace</button>'); return }
  if (!quiet && !tools.git) pane.innerHTML = '<div class="scm-skeleton"><span></span><span></span><span></span></div>';
  // Only the newest request applies, so a slow answer for a previous workspace never wins.
  const request = tools.gitRequest = (tools.gitRequest || 0) + 1;
  try {
    const status = await api(`/git/status?${query({ workspace })}`);
    if (request !== tools.gitRequest || toolsWorkspace() !== workspace) return;
    tools.git = status; tools.gitWorkspace = workspace;
  } catch (error) {
    if (!quiet && request === tools.gitRequest) pane.innerHTML = scmEmpty("Couldn’t read git status", error.message, '<button type="button" class="secondary-button" data-git-action="refresh">Try again</button>');
    return;
  }
  renderScmIndicators();
  if (toolsOpen() && tools.tab === "git") renderGit();
}
const STATUS_LABELS = { M: "Modified", A: "Added", D: "Deleted", R: "Renamed", C: "Copied", U: "Conflict", "?": "Untracked", T: "Type changed" };
const isConflict = change => change.index === "U" || change.workTree === "U" || (change.index === "A" && change.workTree === "A") || (change.index === "D" && change.workTree === "D");
function splitChanges(git) {
  const conflicts = git.changes.filter(isConflict);
  const rest = git.changes.filter(change => !isConflict(change));
  return { conflicts, staged: rest.filter(change => change.staged), unstaged: rest.filter(change => change.unstaged || change.untracked) };
}
/** The branch pill beside the workspace and the change badge on the toolbar button. */
function renderScmIndicators() {
  const git = tools.git && tools.gitWorkspace === toolsWorkspace() ? tools.git : null;
  const pill = $("#branch-pill");
  const count = git?.isRepository ? git.changes.length : 0;
  pill.classList.toggle("hidden", !git?.isRepository);
  if (git?.isRepository) {
    $("#branch-pill-name").textContent = git.branch || "detached";
    $("#branch-pill-sync").textContent = git.upstream ? [git.behind ? `↓${git.behind}` : "", git.ahead ? `↑${git.ahead}` : ""].filter(Boolean).join(" ") : "";
    $("#branch-pill-changes").textContent = count > 99 ? "99+" : String(count);
    $("#branch-pill-changes").classList.toggle("hidden", !count);
    pill.title = `${git.branch || "Detached HEAD"}${git.upstream ? ` · tracking ${git.upstream}` : " · not published"}${count ? ` · ${plural(count, "changed file")}` : " · no changes"}\nOpen source control (Ctrl+Shift+G)`;
  }
  for (const badge of [$("#scm-badge"), $("#scm-tab-count")]) { badge.textContent = count > 99 ? "99+" : String(count); badge.classList.toggle("hidden", !count) }
  $("#tools-button").title = `Source control${count ? ` · ${plural(count, "change")}` : ""} (Ctrl+Shift+G)`;
}
function scmEmpty(title, text, action = "", icon = ICONS.branch) {
  return `<div class="scm-empty"><div class="scm-empty-icon">${icon}</div><strong>${escapeHtml(title)}</strong><p>${escapeHtml(text)}</p>${action}</div>`;
}
function renderGit() {
  const pane = $("#tools-git"); const git = tools.git;
  if (!git || tools.gitWorkspace !== toolsWorkspace()) return;
  const busy = tools.gitBusy ? "disabled" : "";
  const progress = tools.gitBusy ? `<div class="scm-progress" role="status"><span></span>${escapeHtml(tools.gitBusy)}…</div>` : "";
  const error = tools.gitError ? `<div class="scm-error" role="alert"><div><strong>${escapeHtml(tools.gitError.title)}</strong><pre>${escapeHtml(tools.gitError.detail)}</pre></div><button type="button" class="icon-button small" data-git-action="dismiss-error" aria-label="Dismiss">✕</button></div>` : "";
  if (!git.isRepository) {
    renderPreserving(pane, `${progress}${error}${git.gitAvailable
      ? scmEmpty("No git repository", "This workspace isn’t tracked by git yet. Initialize a repository to review, stage and commit StemCode’s changes.", `<button type="button" class="primary-button" data-git-action="init" ${busy}>Initialize repository</button>`)
      : scmEmpty("Git isn’t available", git.message || "Install git on the StemCode server to use source control.")}`);
    return;
  }
  const { conflicts, staged, unstaged } = splitChanges(git);
  const total = git.changes.length;
  renderPreserving(pane, `${progress}${error}
    ${renderBranchBar(git, busy)}
    ${tools.branchPicker ? renderBranchPicker(git) : ""}
    ${renderCommitBox(git, staged, unstaged, conflicts, busy)}
    ${conflicts.length ? scmSection("conflicts", "Merge conflicts", conflicts, "conflict", `<button type="button" class="scm-section-action" data-agent-prompt="resolve" title="Ask StemCode to resolve the conflicts">${ICONS.spark}<span>Resolve</span></button>`) : ""}
    ${staged.length ? scmSection("staged", "Staged changes", staged, "staged", `<button type="button" class="scm-icon-action" data-git-action="unstage-all" title="Unstage all" aria-label="Unstage all" ${busy}>${ICONS.minus}</button>`) : ""}
    ${unstaged.length ? scmSection("changes", "Changes", unstaged, "unstaged", `<button type="button" class="scm-icon-action" data-git-action="discard-all" title="Discard all changes" aria-label="Discard all changes" ${busy}>${ICONS.discard}</button><button type="button" class="scm-icon-action" data-git-action="stage-all" title="Stage all changes" aria-label="Stage all changes" ${busy}>${ICONS.plus}</button>`) : ""}
    ${!total ? `<div class="scm-clean">${ICONS.check}<span><strong>Working tree clean</strong><small>${git.log[0] ? `Last commit: ${escapeHtml(git.log[0].subject)}` : "No commits yet"}</small></span></div>` : ""}
    ${git.log.length ? scmCollapsible("history", "History", git.log.length, `<ol class="git-log">${git.log.map(commit => `<li title="${escapeHtml(`${commit.hash}\n${commit.author} · ${commit.when}`)}"><span class="git-log-dot"></span><div><span>${escapeHtml(commit.subject)}</span><small><code>${escapeHtml(commit.shortHash)}</code> ${escapeHtml(commit.author)} · ${escapeHtml(commit.when)}</small></div><button type="button" class="scm-icon-action" data-copy-hash="${escapeHtml(commit.hash)}" title="Copy commit hash" aria-label="Copy commit hash ${escapeHtml(commit.shortHash)}"><svg viewBox="0 0 24 24"><rect x="8" y="8" width="12" height="12" rx="2"/><path d="M16 8V5a1 1 0 0 0-1-1H5a1 1 0 0 0-1 1v10a1 1 0 0 0 1 1h3"/></svg></button></li>`).join("")}</ol>`) : ""}
    ${scmCollapsible("stemcode", "StemCode", "", renderStemCodeOptions())}`);
  for (const [key, diff] of tools.openDiffs) { const slot = pane.querySelector(`[data-diff-slot="${CSS.escape(key)}"]`); if (slot) slot.innerHTML = diff }
}
function renderBranchBar(git, busy) {
  const remote = git.remotes.length > 0;
  let sync = "";
  if (remote && git.branch) {
    if (!git.upstream) sync = `<button type="button" class="scm-sync" data-git-action="publish" ${busy} title="Push ${escapeHtml(git.branch)} and track it on ${escapeHtml(git.remotes.includes("origin") ? "origin" : git.remotes[0])}">${ICONS.cloud}<span>Publish</span></button>`;
    else {
      const label = git.behind && git.ahead ? "Sync" : git.behind ? "Pull" : git.ahead ? "Push" : "Fetch";
      const title = git.behind && git.ahead ? `Pull ${plural(git.behind, "commit")}, then push ${plural(git.ahead, "commit")}` : git.behind ? `Pull ${plural(git.behind, "commit")} from ${git.upstream}` : git.ahead ? `Push ${plural(git.ahead, "commit")} to ${git.upstream}` : `Up to date with ${git.upstream}. Fetch to check for new commits.`;
      sync = `<button type="button" class="scm-sync ${git.ahead || git.behind ? "pending" : ""}" data-git-action="sync" ${busy} title="${escapeHtml(title)}">${ICONS.sync}<span>${label}</span>${git.behind ? `<small>↓${git.behind}</small>` : ""}${git.ahead ? `<small>↑${git.ahead}</small>` : ""}</button>`;
    }
  }
  return `<div class="scm-branch-bar">
    <button type="button" class="scm-branch" data-git-action="branch-picker" ${busy} aria-expanded="${!!tools.branchPicker}" title="Switch or create a branch">${ICONS.branch}<span>${escapeHtml(git.branch || "Detached HEAD")}</span>${ICONS.chevron}</button>
    ${sync}
    <button type="button" class="scm-icon-action" data-git-action="refresh" ${busy} title="Refresh" aria-label="Refresh">${ICONS.refresh}</button>
    <button type="button" class="scm-icon-action" id="scm-more" ${busy} title="More actions" aria-label="More source control actions" aria-haspopup="menu">${ICONS.more}</button>
  </div>`;
}
function renderBranchPicker(git) {
  const filter = tools.branchPicker.query.trim();
  const lower = filter.toLowerCase();
  const matches = git.branches.filter(name => !lower || name.toLowerCase().includes(lower));
  const exists = git.branches.includes(filter);
  const create = filter && !exists ? `<li><button type="button" class="scm-branch-option create" data-branch-create="${escapeHtml(filter)}">${ICONS.plus}<span>Create branch <strong>${escapeHtml(filter)}</strong></span><small>from ${escapeHtml(git.branch || "HEAD")}</small></button></li>` : "";
  return `<div class="scm-branch-picker">
    <input id="git-branch-filter" value="${escapeHtml(tools.branchPicker.query)}" placeholder="Switch to or create a branch" autocomplete="off" spellcheck="false" aria-label="Branch name">
    <ul role="listbox" aria-label="Branches">${create}${matches.map(name => `<li><button type="button" class="scm-branch-option ${name === git.branch ? "current" : ""}" data-branch-switch="${escapeHtml(name)}" role="option" aria-selected="${name === git.branch}">${name === git.branch ? ICONS.check : ICONS.branch}<span>${escapeHtml(name)}</span>${name === git.branch ? "<small>current</small>" : ""}</button></li>`).join("")}${!matches.length && !create ? '<li class="scm-branch-none">No branches</li>' : ""}</ul>
    <small class="scm-hint">Enter to switch · Esc to close</small>
  </div>`;
}
function renderCommitBox(git, staged, unstaged, conflicts, busy) {
  const amend = tools.amend;
  const all = !staged.length;
  const count = all ? unstaged.length : staged.length;
  const label = amend ? "Amend last commit" : all ? (count ? `Commit all (${count})` : "Commit") : `Commit staged (${count})`;
  const disabled = busy || conflicts.length || (!count && !amend) ? "disabled" : "";
  const hint = conflicts.length ? "Resolve the merge conflicts before committing."
    : amend ? "Adds the staged changes to the last commit. Leave the message empty to keep it."
    : all && count ? "Nothing is staged, so all changes will be committed."
    : !count ? "No changes to commit." : "";
  return `<form class="scm-commit" id="git-commit-form">
    <textarea id="git-commit-message" rows="${Math.min(8, Math.max(2, (tools.commitDraft.match(/\n/g) || []).length + 1))}" maxlength="10000" placeholder="Message (Ctrl+Enter to commit on “${escapeHtml(git.branch || "HEAD")}”)" aria-label="Commit message" spellcheck="true">${escapeHtml(tools.commitDraft)}</textarea>
    <div class="scm-commit-actions">
      <button type="submit" class="primary-button scm-commit-button" ${disabled}>${ICONS.check}<span>${label}</span></button>
      <button type="button" class="secondary-button scm-ai-button" data-agent-prompt="commit" ${count ? "" : "disabled"} title="StemCode writes the message following this repository’s conventions and commits">${ICONS.spark}<span>Ask StemCode</span></button>
    </div>
    <div class="scm-commit-foot"><label><input type="checkbox" id="git-amend" ${amend ? "checked" : ""} ${git.log.length ? "" : "disabled"}> Amend</label>${hint ? `<small>${escapeHtml(hint)}</small>` : ""}</div>
  </form>`;
}
function scmCollapsible(key, title, count, body, actions = "") {
  const collapsed = tools.collapsed.has(key);
  return `<section class="scm-section ${collapsed ? "collapsed" : ""}"><div class="scm-section-head"><button type="button" class="scm-section-toggle" data-scm-toggle="${key}" aria-expanded="${!collapsed}">${ICONS.caret}<span>${escapeHtml(title)}</span>${count !== "" ? `<small>${count}</small>` : ""}</button><span class="scm-section-actions">${actions}</span></div>${collapsed ? "" : `<div class="scm-section-body">${body}</div>`}</section>`;
}
function scmSection(key, title, changes, kind, actions) {
  return scmCollapsible(key, title, changes.length, `<ul class="git-changes">${changes.map(change => gitRow(change, kind)).join("")}</ul>`, actions);
}
function gitRow(change, kind) {
  const staged = kind === "staged";
  const code = kind === "conflict" ? "U" : staged ? change.index : change.untracked ? "?" : change.workTree;
  const key = `${staged ? "s" : "w"}:${change.path}`;
  const slash = change.path.lastIndexOf("/");
  const path = escapeHtml(change.path);
  const busy = tools.gitBusy ? "disabled" : "";
  const action = (name, icon, title) => `<button type="button" data-git-file="${name}" data-path="${path}" data-untracked="${!!change.untracked}" title="${title}" aria-label="${title}: ${path}" ${busy}>${icon}</button>`;
  const mention = `<button type="button" data-mention-path="${path}" title="Mention in chat" aria-label="Mention ${path} in chat">${ICONS.mention}</button>`;
  const actions = kind === "conflict" ? mention + action("stage", ICONS.check, "Mark resolved (stage)")
    : staged ? mention + action("unstage", ICONS.minus, "Unstage")
    : mention + action("discard", ICONS.discard, change.untracked ? "Delete untracked file" : "Discard changes") + action("stage", ICONS.plus, "Stage");
  const label = STATUS_LABELS[code] || code;
  // VS Code letters: U is untracked, ! is a merge conflict.
  const letter = code === "?" ? "U" : code === "U" ? "!" : code;
  const statusClass = code === "?" ? "untracked" : code === "U" ? "conflict" : code.toLowerCase();
  return `<li><div class="git-change ${tools.openDiffs.has(key) ? "open" : ""} ${code === "D" ? "deleted" : ""}"><button type="button" class="git-change-name" data-git-diff="${escapeHtml(key)}" data-path="${path}" data-staged="${staged}" aria-expanded="${tools.openDiffs.has(key)}" title="${label} · ${path}${change.originalPath ? ` (renamed from ${escapeHtml(change.originalPath)})` : ""}\nClick to ${tools.openDiffs.has(key) ? "hide" : "show"} the diff"><span class="git-file">${escapeHtml(change.path.slice(slash + 1))}</span><span class="git-dir">${escapeHtml(slash > 0 ? change.path.slice(0, slash) : "")}</span></button><span class="git-file-actions">${actions}</span><span class="git-status git-status-${statusClass}" title="${label}">${escapeHtml(letter)}</span></div><div data-diff-slot="${escapeHtml(key)}"></div></li>`;
}
function renderStemCodeOptions() {
  return `<div class="scm-options">
    <div class="tools-row"><span>Auto-commit AI edits</span><div class="tools-chips"><button type="button" class="tag-chip" data-run-command="/autocommit status">Status</button><button type="button" class="tag-chip" data-run-command="/autocommit on">On</button><button type="button" class="tag-chip" data-run-command="/autocommit off">Off</button></div></div>
    <div class="tools-row"><span>StemCode edits</span><div class="tools-chips"><button type="button" class="tag-chip" data-run-command="/undo">Undo</button><button type="button" class="tag-chip" data-run-command="/redo">Redo</button><button type="button" class="tag-chip" data-insert-command="/rewind ">Rewind…</button></div></div>
    <div class="tools-row"><span>Worktrees</span><div class="tools-chips"><button type="button" class="tag-chip" data-run-command="/worktree">List</button><button type="button" class="tag-chip" data-insert-command="/worktree ">More…</button></div></div>
    <div class="tools-row"><span>Review</span><div class="tools-chips"><button type="button" class="tag-chip" data-agent-prompt="review">Review my changes</button></div></div>
  </div>`;
}
async function toggleGitDiff(button) {
  const key = button.dataset.gitDiff;
  if (tools.openDiffs.has(key)) { tools.openDiffs.delete(key); renderGit(); return }
  try {
    const { diff } = await api(`/git/diff?${query({ workspace: tools.gitWorkspace, path: button.dataset.path, staged: button.dataset.staged })}`);
    const files = parseUnifiedDiffText(diff);
    for (const file of files) { file.added = file.lines.filter(line => line.type === "add").length; file.removed = file.lines.filter(line => line.type === "del").length; if (/^new file/m.test(diff)) file.operation = "add" }
    tools.openDiffs.set(key, files.length ? files.map(renderDiffFile).join("") : `<div class="tools-note scm-no-diff">${escapeHtml(diff.trim() || "No textual differences (binary file or mode change).")}</div>`);
    renderGit();
  } catch (error) { toast(error.message) }
}
/** Runs a git operation, shows progress in the panel, keeps failures visible, then refreshes. */
async function gitPost(action, body, { busy, success, failure }) {
  if (tools.gitBusy) return null;
  tools.gitBusy = busy; tools.gitError = null; renderGit();
  try {
    const result = await api(`/git/${action}`, { method: "POST", body: JSON.stringify({ workspace: tools.gitWorkspace, ...body }) });
    if (result && result.success === false) throw new Error(result.output || `${failure} failed`);
    if (success) toast(typeof success === "function" ? success(result) : success);
    return result || {};
  } catch (error) { tools.gitError = { title: failure, detail: error.message.trim() }; return null }
  finally { tools.gitBusy = null; tools.openDiffs.clear(); await loadGit({ quiet: true }); renderGit() }
}
async function runGitAction(action) {
  const git = tools.git;
  const { unstaged } = git?.isRepository ? splitChanges(git) : { unstaged: [] };
  $("#scm-menu").classList.add("hidden");
  switch (action) {
    case "refresh": tools.openDiffs.clear(); tools.gitError = null; return loadGit();
    case "dismiss-error": tools.gitError = null; return renderGit();
    case "init": return gitPost("init", {}, { busy: "Initializing", success: "Initialized a git repository", failure: "Couldn’t initialize the repository" });
    case "fetch": return gitPost("fetch", {}, { busy: "Fetching", success: "Fetched from remotes", failure: "Fetch failed" });
    case "pull": return gitPost("pull", {}, { busy: "Pulling", success: result => firstLine(result?.output) || "Pulled", failure: "Pull failed" });
    case "push": case "publish": return gitPost("push", {}, { busy: action === "publish" ? "Publishing branch" : "Pushing", success: action === "publish" ? `Published ${git?.branch}` : "Pushed", failure: "Push failed" });
    case "sync": {
      if (!git?.upstream) return runGitAction("publish");
      if (!git.ahead && !git.behind) return runGitAction("fetch");
      if (git.behind && !(await gitPost("pull", {}, { busy: "Pulling", failure: "Pull failed" }))) return;
      if (git.ahead) return gitPost("push", {}, { busy: "Pushing", success: "Synced with the remote", failure: "Push failed" });
      toast("Pulled the latest commits"); return;
    }
    case "stage-all": return gitPost("stage", { paths: null }, { busy: "Staging", failure: "Couldn’t stage the changes" });
    case "unstage-all": return gitPost("unstage", { paths: null }, { busy: "Unstaging", failure: "Couldn’t unstage the changes" });
    case "discard-all": {
      if (!unstaged.length) return;
      const untracked = unstaged.filter(change => change.untracked).length;
      if (!await confirmAction("Discard all changes?", `This reverts ${plural(unstaged.length - untracked, "modified file")}${untracked ? ` and deletes ${plural(untracked, "untracked file")}` : ""}. Staged changes are kept. This can’t be undone.`, "Discard all")) return;
      return gitPost("discard", { paths: unstaged.map(change => change.path) }, { busy: "Discarding", success: "Discarded the changes", failure: "Couldn’t discard the changes" });
    }
    case "branch-picker":
      tools.branchPicker = tools.branchPicker ? null : { query: "" };
      renderGit();
      if (tools.branchPicker) $("#git-branch-filter")?.focus();
      return;
    case "new-branch": tools.branchPicker = { query: "" }; renderGit(); $("#git-branch-filter")?.focus(); return;
  }
}
function switchBranch(name, create) {
  tools.branchPicker = null;
  return gitPost("branch", { name, create }, { busy: create ? "Creating branch" : "Switching branch", success: create ? `Created and switched to ${name}` : `Switched to ${name}`, failure: create ? "Couldn’t create the branch" : "Couldn’t switch branches" });
}
async function runGitFileAction(button) {
  const path = button.dataset.path;
  const action = button.dataset.gitFile;
  if (action === "discard") {
    const untracked = button.dataset.untracked === "true";
    if (!await confirmAction(untracked ? "Delete untracked file?" : "Discard changes?", untracked ? `“${path}” isn’t tracked by git, so it will be deleted permanently.` : `All changes to “${path}” will be lost. This can’t be undone.`, untracked ? "Delete file" : "Discard")) return;
  }
  const verbs = { stage: ["Staging", "Couldn’t stage"], unstage: ["Unstaging", "Couldn’t unstage"], discard: ["Discarding", "Couldn’t discard"] };
  await gitPost(action, { paths: [path] }, { busy: verbs[action][0], failure: `${verbs[action][1]} ${path}` });
}
async function commitGit(event) {
  event?.preventDefault();
  const git = tools.git;
  if (!git?.isRepository || tools.gitBusy) return;
  const { staged, unstaged, conflicts } = splitChanges(git);
  const message = $("#git-commit-message").value.trim();
  const amend = tools.amend;
  if (conflicts.length) { toast("Resolve the merge conflicts first"); return }
  if (!staged.length && !unstaged.length && !amend) { toast("There are no changes to commit"); return }
  if (!message && !amend) { toast("Write a commit message first, or use Ask StemCode"); $("#git-commit-message").focus(); return }
  tools.commitDraft = message;
  const result = await gitPost("commit", { message, stageAll: !staged.length && !amend, amend }, { busy: "Committing", success: result => firstLine(result?.output) || "Committed", failure: "Commit failed" });
  if (result) { tools.commitDraft = ""; tools.amend = false; renderGit() }
}
function firstLine(text) { return String(text || "").split("\n").find(line => line.trim()) || "" }
const AGENT_PROMPTS = {
  review: () => "Review the current uncommitted git changes in this workspace. Report bugs and risks first, then suggest improvements.",
  commit: () => "Look at the staged git changes in this workspace (git diff --cached; if nothing is staged, the working-tree changes) and commit them with a concise commit message that follows this repository's existing conventions. Do not push.",
  resolve: () => `Resolve the git merge conflicts in this workspace${tools.git ? ` (${tools.git.changes.filter(isConflict).map(change => change.path).join(", ")})` : ""}. Keep the intent of both sides, remove every conflict marker, run the relevant build or tests, and stage the resolved files. Do not commit.`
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
      <div class="mcp-server-head"><span class="mcp-dot ${server.enabled ? "on" : ""}"></span><strong>${escapeHtml(server.name)}</strong><span class="tools-badge">${server.scope === "workspace" ? "Workspace" : "User"}</span><span class="tools-badge">${server.transport}</span>
        <label class="mcp-toggle" title="${server.enabled ? "Disable" : "Enable"} ${escapeHtml(server.name)}"><input type="checkbox" role="switch" data-mcp-toggle="${escapeHtml(server.name)}" data-scope="${server.scope}" ${server.enabled ? "checked" : ""} aria-label="${escapeHtml(server.name)} enabled"></label></div>
      <code class="mcp-summary" title="${escapeHtml(summary)}">${escapeHtml(summary)}</code>
      ${server.overridden ? '<small class="tools-note">Overridden by a workspace entry with the same name.</small>' : ""}
      <div class="tools-chips"><button type="button" class="tag-chip" data-mcp-edit="${escapeHtml(server.name)}" data-scope="${server.scope}">Edit</button><button type="button" class="tag-chip danger" data-mcp-delete="${escapeHtml(server.name)}" data-scope="${server.scope}">Remove</button></div>
    </div>`;
  }).join("");
  pane.innerHTML = `
    <div class="mcp-toolbar"><button type="button" class="primary-button" data-mcp-add>Add server</button><button type="button" class="tag-chip" data-run-command="/mcp" title="Show live connection status in the chat">Live status</button><button type="button" class="tag-chip" data-run-command="/reload" title="Reload MCP servers in the current task">Reload</button></div>
    ${servers || scmEmpty("No MCP servers yet", "MCP servers give StemCode extra tools, such as documentation search, issue trackers or databases.", '<button type="button" class="secondary-button" data-mcp-add>Add your first server</button>', ICONS.plug)}
    <p class="tools-note">Servers come from StemCode's <code>agent-profile.json</code>. Workspace entries override user entries with the same name. Changes apply from each task's next prompt.</p>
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
    <div class="mcp-editor-head"><button type="button" class="scm-icon-action" id="mcp-back" aria-label="Back to servers" title="Back">${ICONS.caret}</button><div class="tools-card-title">${editing.originalName ? `Edit ${escapeHtml(editing.originalName)}` : "Add MCP server"}</div></div>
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
    <div class="mcp-editor-actions"><span id="mcp-status" role="status"></span><button type="button" class="secondary-button" id="mcp-cancel">Cancel</button><button type="submit" class="primary-button">Save</button></div>
  </form>`;
}
function wireMcpEditor() {
  $$('input[name="mcp-transport"]').forEach(radio => radio.onchange = () => $$(".mcp-fields").forEach(group => group.classList.toggle("hidden", group.dataset.transport !== radio.value)));
  $("#mcp-cancel").onclick = $("#mcp-back").onclick = () => { tools.mcpEditing = null; renderMcp() };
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
  if (!await confirmAction("Remove MCP server?", `“${name}” will be removed from the ${scope} configuration. Tasks stop using it from their next prompt.`, "Remove")) return;
  try { await api(`/mcp/${encodeURIComponent(name)}?${query({ scope, workspace: toolsWorkspace() })}`, { method: "DELETE" }); toast(`Removed ${name}`); await loadMcp() }
  catch (error) { toast(error.message) }
}

// ---- Wiring --------------------------------------------------------------------------

(function wireWorkspaceTools() {
  $$("[data-open-tools]").forEach(button => button.onclick = () => toggleTools(button.dataset.openTools));
  $("#branch-pill").onclick = () => toggleTools("git");
  $("#tools-close").onclick = closeTools;
  $$("[data-tools-tab]").forEach(button => button.onclick = () => selectToolsTab(button.dataset.toolsTab));
  $(".tools-tabs").addEventListener("keydown", event => {
    if (!["ArrowLeft", "ArrowRight"].includes(event.key)) return;
    const tabs = $$("[data-tools-tab]"); const index = tabs.findIndex(tab => tab.dataset.toolsTab === tools.tab);
    const next = tabs[(index + (event.key === "ArrowRight" ? 1 : -1) + tabs.length) % tabs.length];
    selectToolsTab(next.dataset.toolsTab); next.focus();
  });
  $("#tools-command-search").oninput = renderCommands;

  const handleAction = target => {
    if (target.dataset.runCommand) { runInTask(target.dataset.runCommand); return true }
    if (target.dataset.insertCommand) { insertIntoComposer(target.dataset.insertCommand); return true }
    if (target.dataset.agentPrompt) { $("#scm-menu").classList.add("hidden"); runInTask(AGENT_PROMPTS[target.dataset.agentPrompt]()); return true }
    if (target.dataset.gitAction) { runGitAction(target.dataset.gitAction); return true }
    return false;
  };
  const panel = $("#tools-panel");
  panel.addEventListener("click", event => {
    const target = event.target.closest("button, [data-insert-command]");
    if (!target || target.disabled) return;
    if (target.id === "scm-more") { toggleMenu($("#scm-menu"), target); return }
    if ("workspaceOpen" in target.dataset) { openWorkspace(); return }
    if (handleAction(target)) return;
    if (target.dataset.scmToggle) { const key = target.dataset.scmToggle; tools.collapsed.has(key) ? tools.collapsed.delete(key) : tools.collapsed.add(key); toolsPrefs.collapsed = [...tools.collapsed]; saveToolsPrefs(); renderGit(); return }
    if (target.dataset.branchSwitch) { if (target.dataset.branchSwitch === tools.git?.branch) { tools.branchPicker = null; renderGit() } else switchBranch(target.dataset.branchSwitch, false); return }
    if (target.dataset.branchCreate) { switchBranch(target.dataset.branchCreate, true); return }
    if (target.dataset.gitFile) { runGitFileAction(target); return }
    if (target.dataset.gitDiff) { toggleGitDiff(target); return }
    if (target.dataset.mentionPath) { insertIntoComposer(`${target.dataset.mentionPath} `, { append: true }); return }
    if (target.dataset.copyHash) { copyText(target.dataset.copyHash, "Commit hash copied"); return }
    if ("mcpAdd" in target.dataset) { editMcp(null); return }
    if (target.dataset.mcpEdit) { editMcp(target.dataset.mcpEdit, target.dataset.scope); return }
    if (target.dataset.mcpDelete) { deleteMcp(target.dataset.mcpDelete, target.dataset.scope); return }
    const copy = target.closest(".tool-copy[data-copy-text]"); if (copy) copyText(copy.dataset.copyText, "Copied to clipboard");
  });
  $("#scm-menu").addEventListener("click", event => { const target = event.target.closest("button"); if (target && !target.disabled) handleAction(target) });
  document.addEventListener("click", event => { if (!event.target.closest("#scm-menu, #scm-more")) $("#scm-menu").classList.add("hidden") });
  panel.addEventListener("change", event => {
    if (event.target.dataset.mcpToggle) toggleMcp(event.target);
    else if (event.target.id === "git-amend") {
      tools.amend = event.target.checked;
      if (tools.amend && !tools.commitDraft.trim() && tools.git?.log[0]) tools.commitDraft = tools.git.log[0].subject;
      renderGit();
    }
  });
  panel.addEventListener("submit", event => { if (event.target.id === "git-commit-form") commitGit(event) });
  panel.addEventListener("input", event => {
    if (event.target.id === "git-commit-message") { tools.commitDraft = event.target.value; event.target.rows = Math.min(8, Math.max(2, (event.target.value.match(/\n/g) || []).length + 1)) }
    else if (event.target.id === "git-branch-filter") { tools.branchPicker.query = event.target.value; renderGit() }
  });
  panel.addEventListener("keydown", event => {
    if (event.target.id === "git-commit-message" && event.key === "Enter" && (event.ctrlKey || event.metaKey)) { event.preventDefault(); commitGit(); return }
    if (event.target.id === "git-branch-filter") {
      if (event.key === "Escape") { event.stopPropagation(); tools.branchPicker = null; renderGit(); $(".scm-branch")?.focus(); return }
      if (event.key === "ArrowDown") { event.preventDefault(); $(".scm-branch-option")?.focus(); return }
      if (event.key === "Enter") {
        event.preventDefault();
        const name = event.target.value.trim(); if (!name) return;
        const git = tools.git;
        const match = git.branches.find(branch => branch === name) || (git.branches.filter(branch => branch.toLowerCase().includes(name.toLowerCase())).length === 1 ? git.branches.find(branch => branch.toLowerCase().includes(name.toLowerCase())) : null);
        if (match) { if (match !== git.branch) switchBranch(match, false); else { tools.branchPicker = null; renderGit() } }
        else switchBranch(name, true);
      }
      return;
    }
    if (event.target.classList?.contains("scm-branch-option") && ["ArrowDown", "ArrowUp"].includes(event.key)) {
      event.preventDefault();
      const options = $$(".scm-branch-option"); const index = options.indexOf(event.target);
      const next = index + (event.key === "ArrowDown" ? 1 : -1);
      if (next < 0) $("#git-branch-filter").focus(); else options[Math.min(next, options.length - 1)].focus();
    }
  });

  // Drag the left edge to resize the docked panel.
  $("#tools-resize").addEventListener("pointerdown", event => {
    if (!toolsDocked()) return;
    event.preventDefault();
    const handle = event.currentTarget; handle.setPointerCapture(event.pointerId);
    document.body.classList.add("resizing-panel");
    const move = moveEvent => { toolsPrefs.width = Math.round(Math.min(Math.max(innerWidth - moveEvent.clientX, 320), Math.min(720, innerWidth - 560))); applyToolsLayout() };
    const up = () => { handle.removeEventListener("pointermove", move); handle.removeEventListener("pointerup", up); document.body.classList.remove("resizing-panel"); saveToolsPrefs() };
    handle.addEventListener("pointermove", move); handle.addEventListener("pointerup", up);
  });
  addEventListener("resize", () => { if (toolsOpen()) applyToolsLayout() });
  // Overlay mode: clicking outside the panel closes it.
  document.addEventListener("mousedown", event => {
    if (!toolsOpen() || toolsDocked()) return;
    if (event.target.closest("#tools-panel, [data-open-tools], #branch-pill, #scm-menu, #confirm-modal, #workspace-modal, #toast")) return;
    closeTools();
  });

  document.addEventListener("keydown", event => {
    if ((event.ctrlKey || event.metaKey) && event.shiftKey && event.key.toLowerCase() === "g") { event.preventDefault(); toggleTools("git"); return }
    if (event.key !== "Escape" || !toolsOpen() || event.target.closest?.("#composer-form")) return;
    if (!$("#scm-menu").classList.contains("hidden")) { $("#scm-menu").classList.add("hidden"); return }
    if (tools.mcpEditing) { tools.mcpEditing = null; renderMcp(); return }
    if (tools.branchPicker) { tools.branchPicker = null; renderGit(); return }
    // A docked panel only closes on Escape when focus is inside it.
    if (!toolsDocked() || panel.contains(document.activeElement)) closeTools();
  });

  // Keep the branch pill and change counts current: after each agent turn,
  // when the tab regains focus, and every 20 seconds while it is visible.
  let lastStatus = null;
  setInterval(() => {
    const status = state.active?.status;
    if (lastStatus && BUSY.includes(lastStatus) && !BUSY.includes(status) && !tools.gitBusy) loadGit({ quiet: true });
    lastStatus = status;
  }, 1500);
  setInterval(() => { if (document.visibilityState === "visible" && !tools.gitBusy) loadGit({ quiet: true }) }, 20000);
  addEventListener("focus", () => { if (!tools.gitBusy) loadGit({ quiet: true }) });

  if (toolsPrefs.open && toolsDocked()) openTools(tools.tab, { focus: false });
  else applyToolsLayout();
})();
