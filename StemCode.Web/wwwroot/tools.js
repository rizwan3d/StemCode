// Tool-call presentation for the web transcript, ported from the VS Code chat view
// (StemCode.VsCode/src/webview/main.ts): file-aware titles, diff views for edits,
// shell and read output, the plan checklist and the per-turn "files modified" summary.
// Everything here returns HTML strings for app.js's keyed transcript renderer.
"use strict";

const TOOL_ICONS = {
  file: '<path d="M14 3H6v18h12V7z"/><path d="M14 3v4h4"/>',
  newFile: '<path d="M14 3H6v18h12V7z"/><path d="M14 3v4h4M12 11v6m-3-3h6"/>',
  edit: '<path d="m4 20 4.5-1 10-10-3.5-3.5-10 10L4 20Zm9-12 3.5 3.5"/>',
  terminal: '<rect x="3" y="4" width="18" height="16" rx="2"/><path d="m7 9 3 3-3 3m5 0h5"/>',
  search: '<circle cx="11" cy="11" r="7"/><path d="m20 20-4-4"/>',
  folder: '<path d="M3 7h6l2 2h10v10H3z"/>',
  globe: '<circle cx="12" cy="12" r="9"/><path d="M3 12h18M12 3a14 14 0 0 1 0 18M12 3a14 14 0 0 0 0 18"/>',
  agent: '<rect x="5" y="8" width="14" height="11" rx="3"/><path d="M12 4v4M9.5 13h.01M14.5 13h.01"/>',
  trash: '<path d="M4 7h16M9 7V4h6v3m-9 0 1 13h10l1-13"/>',
  list: '<path d="M9 6h11M9 12h11M9 18h11M4.5 6h.01M4.5 12h.01M4.5 18h.01"/>',
  bulb: '<path d="M12 3a6 6 0 0 0-3.5 10.9V17h7v-3.1A6 6 0 0 0 12 3ZM9.5 21h5"/>',
  question: '<circle cx="12" cy="12" r="9"/><path d="M9.5 9.2a2.5 2.5 0 1 1 3.4 2.3c-.6.3-.9.8-.9 1.5M12 16.5h.01"/>',
  plug: '<path d="M9 3v5m6-5v5M7 8h10v3a5 5 0 0 1-10 0V8Zm5 8v5"/>',
  tool: '<path d="M14.7 6.3a4 4 0 0 0-5.4 5.4L4 17l3 3 5.3-5.3a4 4 0 0 0 5.4-5.4l-2.5 2.5-2.5-2.5 2.5-2.5Z"/>',
  copy: '<rect x="9" y="9" width="11" height="11" rx="2"/><path d="M5 15V5a1 1 0 0 1 1-1h10"/>'
};
const toolIcon = (name, className = "tool-icon") => `<svg class="${className}" viewBox="0 0 24 24" aria-hidden="true">${TOOL_ICONS[name] || TOOL_ICONS.tool}</svg>`;

const SHELL_TOOLS = new Set(["shell_command", "shell", "bash", "powershell", "run_command"]);
const MAX_DIFF_ROWS = 600;
const OPEN_DIFF_LINE_LIMIT = 400;

// ---- Parsing ----------------------------------------------------------------

function parseToolArgs(text) {
  try { const value = JSON.parse(text || "{}"); return value && typeof value === "object" && !Array.isArray(value) ? value : {} } catch { return {} }
}
function firstString(source, keys) {
  for (const key of keys) {
    const value = source?.[key];
    if (typeof value === "string" && value.trim()) return value;
    if (Array.isArray(value) && value.length && value.every(item => typeof item === "string")) return value.join(" ");
  }
  return "";
}
function splitContentLines(content) {
  const lines = String(content ?? "").replace(/\r\n/g, "\n").split("\n");
  if (lines.length > 1 && lines.at(-1) === "") lines.pop();
  return lines;
}
function normalizeDiffLine(line) {
  const text = String(line || "");
  if (text.startsWith("+") && !text.startsWith("+++")) return { type: "add", text: text.slice(1) };
  if (text.startsWith("-") && !text.startsWith("---")) return { type: "del", text: text.slice(1) };
  if (text.startsWith("@@")) return { type: "meta", text };
  return { type: "context", text: text.startsWith(" ") ? text.slice(1) : text };
}
function parsePatchText(text) {
  const value = String(text || "");
  if (!value || (!value.includes("*** ") && !value.includes("@@") && !value.includes("diff --git"))) return [];
  return /\*\*\* (Begin Patch|Add File:|Update File:|Delete File:)/.test(value) ? parseApplyPatchText(value) : parseUnifiedDiffText(value);
}
function parseApplyPatchText(text) {
  const files = []; let current = null;
  for (const line of String(text || "").split(/\r?\n/)) {
    const file = line.match(/^\*\*\*\s+(Add|Update|Delete) File:\s+(.+)$/);
    if (file) { current = { path: file[2].trim(), operation: file[1].toLowerCase(), lines: [] }; files.push(current); continue }
    const move = line.match(/^\*\*\*\s+Move to:\s+(.+)$/);
    if (move && current) { current.movedTo = move[1].trim(); continue }
    if (!current || line === "*** Begin Patch" || line === "*** End Patch" || line === "*** End of File") continue;
    current.lines.push(normalizeDiffLine(line));
  }
  return files.filter(file => file.lines.length || file.operation === "delete");
}
function parseUnifiedDiffText(text) {
  const files = []; let current = null;
  for (const line of String(text || "").split(/\r?\n/)) {
    const git = line.match(/^diff --git\s+a\/(.+?)\s+b\/(.+)$/);
    if (git) { current = { path: git[2].trim(), lines: [] }; files.push(current); continue }
    const added = line.match(/^\+\+\+\s+(?:b\/)?(.+)$/);
    if (added && !line.includes("/dev/null")) { if (current) current.path = added[1].trim(); else { current = { path: added[1].trim(), lines: [] }; files.push(current) } continue }
    const removed = line.match(/^---\s+(?:a\/)?(.+)$/);
    if (removed) { if (!current && !line.includes("/dev/null")) { current = { path: removed[1].trim(), lines: [] }; files.push(current) } continue }
    if (!current) continue;
    if (line.startsWith("@@")) current.lines.push({ type: "meta", text: line });
    else if (line.startsWith("+")) current.lines.push({ type: "add", text: line.slice(1) });
    else if (line.startsWith("-")) current.lines.push({ type: "del", text: line.slice(1) });
    else if (line.startsWith(" ")) current.lines.push({ type: "context", text: line.slice(1) });
  }
  return files.filter(file => file.lines.length);
}

/** Builds per-file diffs from a tool call's arguments (what the agent asked to change). */
function toolDiffFiles(name, args) {
  const path = firstString(args, ["path", "file", "filePath", "file_path", "target"]);
  switch (name) {
    case "apply_patch": return parsePatchText(firstString(args, ["patch", "diff", "input"]));
    case "file_write": return path && typeof args.content === "string" ? [{ path, operation: args.overwrite ? "update" : "add", lines: splitContentLines(args.content).map(text => ({ type: "add", text })) }] : [];
    case "search_and_replace": return path && typeof args.search === "string" ? [{ path, operation: "update", lines: [...splitContentLines(args.search).map(text => ({ type: "del", text })), ...splitContentLines(args.replace ?? "").map(text => ({ type: "add", text }))] }] : [];
    case "insert_content": {
      if (!path || typeof args.content !== "string") return [];
      const at = Number(args.line) > 0 ? Number(args.line) : 1;
      return [{ path, operation: "update", lines: [{ type: "meta", text: `@@ -${at},0 +${at} @@` }, ...splitContentLines(args.content).map(text => ({ type: "add", text }))] }];
    }
    case "file_delete": return path ? [{ path, operation: "delete", lines: [] }] : [];
  }
  const patch = firstString(args, ["patch", "diff"]);
  return patch ? parsePatchText(patch) : [];
}

/** Line counts the edit tools report in their result, e.g. "Updated src/a.js (+3 -1)." or "Update: src/a.js (+3 -1)". */
function reportedFileStats(output) {
  const stats = new Map();
  for (const line of String(output || "").split(/\r?\n/)) {
    const match = line.match(/^(?:(Created|Updated|Add|Update|Delete|Move|Rename)\b:?\s+)?(?:.+?\s+->\s+)?(.+?)\s+\(\+(\d+)\s+-(\d+)\)\.?$/);
    if (!match) continue;
    const path = match[2].replace(/^(?:Replaced \d+ match(?:es)? in|Updated|Created)\s+/, "").trim();
    stats.set(normalizePathKey(path), { added: Number(match[3]), removed: Number(match[4]), verb: match[1] || "" });
  }
  return stats;
}
function normalizePathKey(path) { return String(path || "").replace(/\\/g, "/").replace(/^\.\//, "").toLowerCase() }

/** Strips the "Tool 'x' completed." line the SDK puts in front of every result. */
function toolOutputBody(output) {
  return String(output || "").replace(/^Tool '[^']+' completed\.\r?\n/, "");
}

function workspaceRelative(path) {
  const normalized = String(path || "").replace(/\\/g, "/");
  const root = String(state.active?.workspace || state.workspace || "").replace(/\\/g, "/").replace(/\/+$/, "");
  return root && normalized.toLowerCase().startsWith(`${root.toLowerCase()}/`) ? normalized.slice(root.length + 1) : normalized;
}
function humanizeToolName(name) {
  const value = String(name || "Tool").replace(/^custom__/, "").replace(/_/g, " ").trim();
  return value.charAt(0).toUpperCase() + value.slice(1);
}

// ---- Model -------------------------------------------------------------------

const toolModelCache = new Map();
function resetToolModels() { toolModelCache.clear() }

/** Everything the transcript needs to show one tool call, computed once per event revision. */
function toolModel(event) {
  const key = `${event.sequence}|${event.status}|${(event.content || "").length}|${(event.result || "").length}`;
  const cached = toolModelCache.get(key);
  if (cached) return cached;
  if (toolModelCache.size > 3000) toolModelCache.clear();
  const name = String(event.name || "");
  const args = parseToolArgs(event.content);
  const files = toolDiffFiles(name, args);
  const failed = event.status === "error" || event.status === "failed";
  const reported = failed ? new Map() : reportedFileStats(toolOutputBody(event.result));
  for (const file of files) {
    let added = 0, removed = 0;
    for (const line of file.lines) { if (line.type === "add") added++; else if (line.type === "del") removed++ }
    const stated = reported.get(normalizePathKey(file.path)) || reported.get(normalizePathKey(workspaceRelative(file.path))) || (files.length === 1 && reported.size === 1 ? [...reported.values()][0] : null);
    file.added = stated ? stated.added : added;
    file.removed = stated ? stated.removed : removed;
    if (stated?.verb === "Created" || stated?.verb === "Add") file.operation = "add";
    else if (stated?.verb === "Updated" && file.operation === "add") file.operation = "update";
  }
  const model = { name, args, files, failed, ...presentTool(name, args, files) };
  toolModelCache.set(key, model);
  return model;
}

function presentTool(name, args, files) {
  const path = firstString(args, ["path", "file", "filePath", "file_path", "target"]);
  const target = (value, title = value) => ({ target: value, targetTitle: title });
  const fileTarget = path ? target(workspaceRelative(path), path) : target("");
  if (files.length) {
    const totals = files.reduce((sum, file) => ({ added: sum.added + file.added, removed: sum.removed + file.removed }), { added: 0, removed: 0 });
    const which = files.length > 1 ? target(`${files.length} files`, files.map(file => file.path).join("\n")) : target(workspaceRelative(files[0].path), files[0].path);
    const operations = new Set(files.map(file => file.operation));
    const verb = operations.size === 1 && operations.has("add") ? "Create" : operations.size === 1 && operations.has("delete") ? "Delete" : name === "file_write" ? "Write" : "Edit";
    return { verb, icon: verb === "Create" ? "newFile" : verb === "Delete" ? "trash" : "edit", stats: verb === "Delete" && !totals.added && !totals.removed ? null : totals, ...which };
  }
  if (SHELL_TOOLS.has(name)) return { verb: "Run", icon: "terminal", ...target(firstString(args, ["command", "cmd", "script"]) || firstString(args, ["terminal_action"]) || "command") };
  if (name === "file_read") {
    // file_read offsets are 1-based.
    const offset = Number(args.offset) || 1; const limit = Number(args.limit) || 0;
    return { verb: "Read", icon: "file", ...fileTarget, meta: limit ? `lines ${offset}–${offset + limit - 1}` : offset > 1 ? `from line ${offset}` : "" };
  }
  if (name === "directory_list") return { verb: "List", icon: "folder", ...(path ? fileTarget : target(".")), meta: args.recursive ? "recursive" : "" };
  if (["text_search", "search_files", "codebase_index", "code_intelligence", "grep", "glob"].includes(name)) return { verb: "Search", icon: "search", ...target(firstString(args, ["query", "pattern", "glob", "regex", "symbol", "search"]) || (path ? workspaceRelative(path) : "workspace")) };
  if (name.startsWith("web_search")) return { verb: "Search web", icon: "globe", ...target(firstString(args, ["query", "q"])) };
  if (name === "headless_browser" || firstString(args, ["url", "uri"])) return { verb: "Browse", icon: "globe", ...target(firstString(args, ["url", "uri", "action"])) };
  if (name === "file_delete") return { verb: "Delete", icon: "trash", ...fileTarget };
  if (name === "agent_delegate" || name === "agent_orchestrate") {
    const agent = firstString(args, ["agent", "profile", "agentName"]); const task = firstString(args, ["task", "prompt", "input", "goal"]);
    return { verb: name === "agent_orchestrate" ? "Orchestrate" : "Delegate", icon: "agent", ...target([agent && `@${agent}`, task].filter(Boolean).join(" — "), task) };
  }
  if (name === "skill_load") return { verb: "Load skill", icon: "bulb", ...target(firstString(args, ["name", "skill"])) };
  if (name === "update_plan" || name === "planning_mode") return { verb: "Plan", icon: "list", ...target("") };
  if (name === "ask_question") return { verb: "Ask", icon: "question", ...target(firstString(args, ["question", "prompt"])) };
  if (name === "repo_memory" || name === "lesson_memory") return { verb: "Memory", icon: "bulb", ...target(firstString(args, ["action", "operation", "key", "query"])) };
  if (name.startsWith("mcp__")) { const [, server = "", ...rest] = name.split("__"); return { verb: humanizeToolName(rest.join("__") || server), icon: "plug", ...target(server ? `MCP · ${server}` : "MCP") } }
  return { verb: humanizeToolName(name), icon: "tool", ...(path ? fileTarget : target(firstString(args, ["query", "command", "name", "url"]))) };
}

// ---- Rendering ---------------------------------------------------------------

function renderToolCard(event, sequence, status) {
  const model = toolModel(event);
  const running = ["running", "pending"].includes(event.status);
  const diffLines = model.files.reduce((total, file) => total + file.lines.length, 0);
  const open = model.failed || (model.files.length > 0 && diffLines > 0 && diffLines <= OPEN_DIFF_LINE_LIMIT);
  const stats = model.stats ? `<span class="tool-stats"><span class="stat-added">+${model.stats.added}</span><span class="stat-removed">−${model.stats.removed}</span></span>` : "";
  const firstLine = String(model.target || "").split("\n")[0];
  const summary = `<summary class="tool-summary"><span class="activity-status"></span>${toolIcon(model.icon)}<span class="tool-verb">${escapeHtml(model.verb)}</span>${firstLine ? `<span class="tool-target ${model.icon === "terminal" ? "mono" : ""}" title="${escapeHtml(model.targetTitle || model.target)}">${escapeHtml(firstLine)}</span>` : ""}${stats}${model.meta ? `<span class="tool-meta">${escapeHtml(model.meta)}</span>` : ""}<span class="activity-state">${running ? "Running" : model.failed ? "Failed" : ""}</span><span class="disclosure-chevron">&rsaquo;</span></summary>`;
  return `<article class="activity-card tool-card ${status}" data-sequence="${sequence}" data-tool="${escapeHtml(model.name)}"><details data-disclosure="tool-${sequence}" ${open ? "open" : ""}>${summary}<div class="tool-body">${renderToolBody(event, model, running)}</div></details></article>`;
}

function renderToolBody(event, model, running) {
  const output = toolOutputBody(event.result).trim();
  const parts = [];
  if (model.files.length) {
    parts.push(model.files.map(renderDiffFile).join(""));
    // The edit tools' own summary repeats the stats; show output only when it says something new.
    if (model.failed && output) parts.push(`<div class="tool-error">${escapeHtml(output)}</div>`);
  } else if (model.icon === "terminal") {
    const command = firstString(model.args, ["command", "cmd", "script"]);
    const cwd = firstString(model.args, ["workingDirectory", "cwd"]);
    parts.push(`<div class="terminal-block"><div class="terminal-command"><span class="terminal-prompt">$</span><code>${escapeHtml(command)}</code><button type="button" class="tool-copy" data-copy-text="${escapeHtml(command)}" title="Copy command" aria-label="Copy command">${toolIcon("copy", "")}</button></div>${cwd ? `<div class="terminal-cwd">in ${escapeHtml(workspaceRelative(cwd))}</div>` : ""}${output ? `<pre class="terminal-output">${escapeHtml(output)}</pre>` : running ? "" : '<div class="terminal-empty">No output</div>'}</div>`);
  } else if (model.name === "file_read" && output && !model.failed) {
    parts.push(renderFileRead(firstString(model.args, ["path"]), output));
  } else {
    if (Object.keys(model.args).length) parts.push(`<div class="activity-section"><span>Input</span><pre>${escapeHtml(JSON.stringify(model.args, null, 2))}</pre></div>`);
    if (output) parts.push(`<div class="activity-section"><span>Output</span><pre>${escapeHtml(prettyJson(output))}</pre></div>`);
  }
  if (running) parts.push('<div class="tool-running">Running&hellip;</div>');
  return parts.join("");
}

/** file_read output is "<content>\n1: line\n2: line\n</content>\n\nShowing lines a-b of n."; show it as numbered code. */
function renderFileRead(path, output) {
  const block = output.match(/<content>\r?\n?([\s\S]*?)\r?\n?<\/content>/);
  const footer = (output.match(/Showing lines [^\n]+/) || [""])[0];
  const numbers = [], code = [];
  for (const line of (block ? block[1] : output).split(/\r?\n/)) {
    const match = line.match(/^(\d+): ?(.*)$/);
    numbers.push(match ? match[1] : ""); code.push(match ? match[2] : line);
  }
  const text = code.join("\n");
  const language = languageFromPath(path);
  const body = text.length < 60000 ? highlightCode(text, language) : escapeHtml(text);
  return `<div class="code-block tool-code"><div class="code-header"><span title="${escapeHtml(path)}">${escapeHtml(workspaceRelative(path) || "file")}</span><button type="button" class="code-copy" title="Copy code">Copy</button></div><div class="code-gutter-wrap"><pre class="code-gutter" aria-hidden="true">${numbers.join("\n")}</pre><pre><code class="hljs">${body}</code></pre></div>${footer ? `<div class="code-footer">${escapeHtml(footer)}</div>` : ""}</div>`;
}

function renderDiffFile(file) {
  const added = file.added ?? 0, removed = file.removed ?? 0;
  const kind = file.operation === "add" ? "diff-created" : file.operation === "delete" ? "diff-deleted" : "";
  const label = file.operation === "add" ? "New" : file.operation === "delete" ? "Deleted" : "";
  const counter = { old: 1, next: 1 };
  const rows = file.lines.slice(0, MAX_DIFF_ROWS).map(line => {
    const number = diffLineNumber(line, counter);
    const sign = line.type === "add" ? "+" : line.type === "del" ? "-" : "";
    return `<div class="diff-line diff-${line.type}"><span class="diff-line-number">${number}</span><span class="diff-line-sign">${sign}</span><span class="diff-line-code">${escapeHtml(line.text) || " "}</span></div>`;
  }).join("");
  const hidden = file.lines.length - MAX_DIFF_ROWS;
  const copy = [`--- ${file.path}`, `+++ ${file.movedTo || file.path}`, ...file.lines.map(line => (line.type === "add" ? "+" : line.type === "del" ? "-" : line.type === "meta" ? "" : " ") + line.text)].join("\n");
  return `<div class="diff-view ${kind}"><div class="diff-header"><span class="diff-path" title="${escapeHtml(file.path)}">${escapeHtml(workspaceRelative(file.path))}${file.movedTo ? ` → ${escapeHtml(workspaceRelative(file.movedTo))}` : ""}</span>${label ? `<span class="diff-badge">${label}</span>` : ""}<span class="diff-stat"><span class="stat-added">+${added}</span> <span class="stat-removed">−${removed}</span></span>${file.lines.length ? `<button type="button" class="tool-copy" data-copy-text="${escapeHtml(copy)}" title="Copy diff" aria-label="Copy diff">${toolIcon("copy", "")}</button>` : ""}</div>${rows ? `<div class="diff-body">${rows}</div>` : ""}${hidden > 0 ? `<div class="diff-more">${hidden.toLocaleString()} more line${hidden === 1 ? "" : "s"} not shown</div>` : ""}</div>`;
}

function diffLineNumber(line, counter) {
  if (line.type === "meta") {
    const hunk = line.text.match(/@@\s+-(\d+)(?:,\d+)?\s+\+(\d+)(?:,\d+)?\s+@@/);
    if (hunk) { counter.old = Number(hunk[1]); counter.next = Number(hunk[2]) }
    return "";
  }
  if (line.type === "add") return String(counter.next++);
  if (line.type === "del") return String(counter.old++);
  counter.old++; return String(counter.next++);
}

const LANGUAGE_BY_EXTENSION = { js: "javascript", mjs: "javascript", cjs: "javascript", jsx: "javascript", ts: "typescript", tsx: "typescript", cs: "csharp", py: "python", rb: "ruby", rs: "rust", go: "go", java: "java", kt: "kotlin", swift: "swift", c: "c", h: "c", cpp: "cpp", hpp: "cpp", css: "css", scss: "scss", html: "xml", xml: "xml", csproj: "xml", props: "xml", json: "json", md: "markdown", yml: "yaml", yaml: "yaml", sh: "bash", ps1: "powershell", sql: "sql", php: "php", toml: "ini", ini: "ini", dockerfile: "dockerfile" };
function languageFromPath(path) {
  const name = String(path || "").split(/[\\/]/).pop().toLowerCase();
  if (name === "dockerfile") return "dockerfile";
  return LANGUAGE_BY_EXTENSION[name.includes(".") ? name.split(".").pop() : ""] || "";
}

/** The agent's plan as a checklist. Earlier plan updates in the same turn are hidden by app.js. */
function renderPlanCard(event, sequence, busy) {
  let plan = {};
  try { plan = JSON.parse(event.content || "{}") } catch { }
  const tasks = Array.isArray(plan.tasks) ? plan.tasks : [];
  if (!tasks.length) return `<div class="status-row" data-sequence="${sequence}">Plan cleared</div>`;
  const done = Math.min(Number(plan.completedTaskCount) || 0, tasks.length);
  const items = tasks.map((task, index) => {
    const state = index < done ? "done" : index === done && busy ? "current" : "pending";
    return `<li class="plan-item ${state}"><span class="plan-dot" aria-hidden="true"></span><span>${escapeHtml(task)}</span></li>`;
  }).join("");
  return `<article class="plan-card" data-sequence="${sequence}"><div class="plan-header">${toolIcon("list")}<strong>Plan</strong><span class="plan-count">${done} / ${tasks.length}</span><span class="plan-progress"><span style="width:${Math.round(done / tasks.length * 100)}%"></span></span></div><ol class="plan-list">${items}</ol></article>`;
}

/** Aggregates the successful file edits of a turn, keyed by path. */
function summarizeTurnEdits(events) {
  const byPath = new Map();
  for (const event of events) {
    if (event.type !== "tool" || event.status !== "complete") continue;
    for (const file of toolModel(event).files) {
      const key = normalizePathKey(file.path);
      const entry = byPath.get(key) || { path: file.path, added: 0, removed: 0, created: false, deleted: false, edits: 0 };
      entry.added += file.added; entry.removed += file.removed; entry.edits++;
      if (file.operation === "add" && entry.edits === 1) entry.created = true;
      entry.deleted = file.operation === "delete";
      byPath.set(key, entry);
    }
  }
  return [...byPath.values()].map(entry => ({ ...entry, action: entry.deleted ? "Deleted" : entry.created ? "Created" : "Edited" }));
}

function renderEditsSummary(files) {
  if (!files?.length) return "";
  const totals = files.reduce((sum, file) => ({ added: sum.added + file.added, removed: sum.removed + file.removed }), { added: 0, removed: 0 });
  const rows = files.map(file => {
    const relative = workspaceRelative(file.path); const slash = relative.lastIndexOf("/");
    return `<li><span class="edit-badge edit-${file.action.toLowerCase()}" title="${file.action}">${file.action.charAt(0)}</span><span class="edit-name" title="${escapeHtml(file.path)}">${escapeHtml(relative.slice(slash + 1))}</span><span class="edit-dir">${escapeHtml(slash > 0 ? relative.slice(0, slash) : "")}</span><span class="tool-stats"><span class="stat-added">+${file.added}</span><span class="stat-removed">−${file.removed}</span></span></li>`;
  }).join("");
  return `<details class="edits-summary" data-disclosure="edits" open><summary>${toolIcon("file")}<strong>${files.length} file${files.length === 1 ? "" : "s"} changed</strong><span class="tool-stats"><span class="stat-added">+${totals.added}</span><span class="stat-removed">−${totals.removed}</span></span><span class="disclosure-chevron">&rsaquo;</span></summary><ul>${rows}</ul></details>`;
}

/** A short description of what the agent is doing right now, for the progress row. */
function describeActivity(events, status) {
  if (status === "waiting-input") return "Waiting for your input";
  if (status === "queued") return "Queued";
  const last = events.at(-1);
  if (last?.type === "tool" && ["running", "pending"].includes(last.status)) {
    const model = toolModel(last);
    const target = String(model.target || "").split("\n")[0];
    return `${model.verb}${target ? ` ${target.length > 60 ? `${target.slice(0, 57)}…` : target}` : ""}`;
  }
  if (last?.type === "message" && last.role === "assistant" && last.status === "streaming") return "Writing";
  if (last?.type === "reasoning") return "Thinking";
  return "Working";
}
