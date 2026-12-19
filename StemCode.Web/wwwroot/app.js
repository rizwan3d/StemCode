const state = { bootstrap: null, settings: null, conversations: [], active: null, workspace: null, browsePath: null, browseSelection: null, eventSource: null, followOutput: true, attachments: [], showArchived: false, searchTimer: null, folders: [], prompts: [], tags: [], tagFilter: null, collapsedFolders: new Set(JSON.parse(localStorage.getItem("stemcode-collapsed-folders") || "[]")), folderMenuId: null, controlsTags: [], editingPromptId: null, feedbackSequence: null, pickerIndex: -1, recognition: null, speakingSequence: null, queues: new Map(), draining: new Set(), pickerMode: null };
const PREF_DEFAULTS = { sendKey: "enter", width: "normal", font: "normal", voice: "", notify: false, wrap: false, usage: true };
const prefs = { ...PREF_DEFAULTS, ...(() => { try { return JSON.parse(localStorage.getItem("stemcode-prefs") || "{}") } catch { return {} } })() };
const BUSY = ["queued", "running", "waiting-input"];
const $ = selector => document.querySelector(selector); const $$ = selector => [...document.querySelectorAll(selector)];
const api = async (path, options = {}) => {
  // X-StemCode-Request marks the call as coming from this page (the server rejects cross-site writes without it).
  const headers = { "X-StemCode-Request": "1", ...(typeof options.body === "string" ? { "Content-Type": "application/json" } : {}), ...(options.headers || {}) };
  let response;
  try { response = await fetch(`/api${path}`, { ...options, headers }) } catch { throw new Error("Cannot reach the StemCode server. Check your connection and try again.") }
  if (!response.ok) {
    let message = `Request failed (${response.status})`;
    try { message = (await response.json()).error || message } catch { }
    if (response.status === 429) message = "Too many failed sign-ins from this address. Try again in a few minutes.";
    const error = new Error(message); error.status = response.status; throw error;
  }
  if (response.status === 204 || response.status === 202) return null;
  const text = await response.text();
  return text ? JSON.parse(text) : null;
};
const escapeHtml = value => (value ?? "").replace(/[&<>"']/g, char => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" }[char]));
const highlightCode = (code, language) => {
  const hljs = window.hljs;
  if (!hljs) return escapeHtml(code);
  try {
    if (language && hljs.getLanguage(language)) return hljs.highlight(code, { language, ignoreIllegals: true }).value;
    return code.length < 20000 ? hljs.highlightAuto(code).value : escapeHtml(code);
  } catch { return escapeHtml(code) }
};
const markdown = typeof window.markdownit === "function" ? window.markdownit({ html: false, linkify: true, typographer: true }) : null;
if (markdown) {
  // Code fences get a header with the language and a copy button (handled by delegation on the transcript).
  markdown.renderer.rules.fence = (tokens, index) => {
    const token = tokens[index];
    const language = (token.info || "").trim().split(/\s+/)[0].toLowerCase();
    return `<div class="code-block"><div class="code-header"><span>${escapeHtml(language || "text")}</span><button type="button" class="code-copy" title="Copy code">Copy</button></div><pre><code class="hljs${language ? ` language-${escapeHtml(language)}` : ""}">${highlightCode(token.content, language)}</code></pre></div>`;
  };
  const defaultLinkOpen = markdown.renderer.rules.link_open || ((tokens, index, options, env, renderer) => renderer.renderToken(tokens, index, options));
  markdown.renderer.rules.link_open = (tokens, index, options, env, renderer) => {
    tokens[index].attrSet("target", "_blank");
    tokens[index].attrSet("rel", "noopener noreferrer");
    return defaultLinkOpen(tokens, index, options, env, renderer);
  };
}
const renderMarkdown = value => markdown ? markdown.render(String(value ?? "")) : escapeHtml(value).replace(/\r?\n/g, "<br>");
function toast(message) { const el = $("#toast"); el.textContent = message; el.classList.remove("hidden"); clearTimeout(toast.timer); toast.timer = setTimeout(() => el.classList.add("hidden"), 2600) }
async function boot() { try { applyTheme(localStorage.getItem("stemcode-theme") || "system"); state.bootstrap = await api("/bootstrap"); state.settings = state.bootstrap.settings; state.conversations = state.bootstrap.conversations; state.folders = state.bootstrap.folders || []; state.prompts = state.bootstrap.prompts || []; state.tags = state.bootstrap.tags || []; applyPrefs(); populateAgentOptions(state.bootstrap.profiles); populateSettings(); startBackgroundRefresh(); renderSidebar(); syncControls(); restoreDraft(); if (!state.settings.onboardingComplete) openSettings(); else if (state.conversations.length) await openConversation(state.conversations[0].id) } catch (error) { toast(error.message) } }
function populateSettings() { const providers = state.bootstrap.providers; $("#provider-select").innerHTML = providers.map(p => `<option value="${p.value}">${escapeHtml(p.label)}</option>`).join(""); const s = state.settings; $("#provider-select").value = s.provider; $("#base-url-input").value = s.baseUrl || ""; $("#settings-profile").value = s.profile; $("#thinking-select").value = s.thinkingMode; $("#settings-reasoning").value = s.reasoningEffort; $("#show-reasoning").checked = s.showReasoning; $("#telemetry").checked = s.productTelemetry; $("#auto-approve").checked = s.autoApproveTools; $("#custom-instructions").value = s.customInstructions || ""; $("#transport-select").value = s.openAiTransport || "ChatCompletions"; $("#api-key-input").value = ""; $("#settings-status").textContent = ""; populatePrefs(); renderPromptLibrary(); $("#profile-select").value = s.profile; $("#reasoning-select").value = s.reasoningEffort; providerChanged() }
function syncControls() { const s = state.settings; $("#provider-label").textContent = s.onboardingComplete ? `${providerName(s.provider)} · ${s.model}` : "Setup required"; renderModelSelect(); $("#send-button").disabled = !s.onboardingComplete || !state.workspace || !!state.sending; $("#workspace-name").textContent = state.workspace ? shortPath(state.workspace) : "Select workspace"; const active = !!state.active; ["#pin-chat", "#archive-chat", "#rename-chat", "#clone-chat", "#delete-chat", "#controls-chat", "#task-menu-button"].forEach(id => $(id).disabled = !active); $$("[data-export]").forEach(button => button.disabled = !active); if (!active) $("#chat-menu").classList.add("hidden"); if (!active) closeControls(); document.title = state.active ? `${BUSY.includes(state.active.status) ? "● " : ""}${state.active.title} · StemCode` : "StemCode Web"; $("#pin-chat").textContent = state.active?.pinned ? "Unpin task" : "Pin task"; $("#archive-chat").textContent = state.active?.archived ? "Restore task" : "Archive task" }
function availableModels() { return [...new Set([...(state.settings.availableModels || []), state.settings.model].filter(Boolean))].sort((a, b) => a.localeCompare(b)) }
function renderModelSelect() { const button = $("#model-button"); $("#model-button-label").textContent = state.settings.model || "Choose model"; button.title = state.settings.onboardingComplete ? `${providerName(state.settings.provider)} · ${state.settings.model}` : "Configure a provider first"; button.disabled = !state.settings.onboardingComplete || ["queued", "running"].includes(state.active?.status); if (button.disabled) closeModelPicker(); else if (!$("#model-picker").classList.contains("hidden")) renderModelPicker() }
function renderModelPicker() { const query = $("#model-search").value.trim().toLowerCase(); const models = availableModels().filter(model => !query || model.toLowerCase().includes(query)); $("#model-picker-provider").textContent = providerName(state.settings.provider); $("#model-list").innerHTML = models.length ? models.map(model => `<button type="button" class="model-option ${model === state.settings.model ? "active" : ""}" role="option" aria-selected="${model === state.settings.model}" data-model="${escapeHtml(model)}"><span class="model-option-check">${model === state.settings.model ? "✓" : ""}</span><span><strong>${escapeHtml(model)}</strong><small>${model === state.settings.model ? "Current model" : escapeHtml(providerName(state.settings.provider))}</small></span></button>`).join("") : '<div class="model-empty">No matching models</div>'; $$('.model-option').forEach(option => option.onclick = () => selectModel(option.dataset.model)) }
function commandMatches(command, query) { const value = query.replace(/^\//, "").toLowerCase(); return !value || command.commandName.toLowerCase().includes(value) || command.description.toLowerCase().includes(value) }
function renderCommandPicker() {
  const query = $("#prompt").value.trim();
  const value = query.replace(/^\//, "").toLowerCase();
  const prompts = state.prompts.filter(prompt => !value || prompt.command.includes(value) || prompt.title.toLowerCase().includes(value));
  const custom = typeof workspaceCustomCommands === "function" ? workspaceCustomCommands() : [];
  const commands = [...custom, ...(state.bootstrap?.commands || [])].filter(command => commandMatches(command, query));
  const promptHtml = prompts.map(prompt => `<button type="button" class="command-option prompt-option" data-prompt-id="${prompt.id}"><strong>/${escapeHtml(prompt.command)}</strong><span>${escapeHtml(prompt.title)}</span><small>Saved prompt · ${escapeHtml(prompt.content.replace(/\s+/g, " ").slice(0, 80))}</small></button>`).join("");
  const commandHtml = commands.map(command => `<button type="button" class="command-option" data-usage="${escapeHtml(command.usage)}"><strong>/${escapeHtml(command.commandName)}</strong><span>${escapeHtml(command.description)}</span><small>${command.source === "custom" ? "Custom command · " : ""}${escapeHtml(command.usage)}</small></button>`).join("");
  state.pickerMode = "command"; $("#command-picker-title").textContent = "Commands & prompts"; $("#command-picker-subtitle").textContent = "StemCode commands and your saved prompts";
  $("#command-list").innerHTML = (promptHtml ? `<div class="command-section">Your prompts</div>${promptHtml}` : "") + (commandHtml ? `${promptHtml ? '<div class="command-section">StemCode commands</div>' : ""}${commandHtml}` : "") || '<div class="model-empty">No matching commands or prompts</div>';
  state.pickerIndex = -1;
  $$('.command-option').forEach(option => option.onclick = () => chooseCommandOption(option));
}
async function chooseCommandOption(option) {
  if (option.dataset.filePath) { insertMention(option.dataset.filePath); return }
  const prompt = option.dataset.promptId ? state.prompts.find(item => item.id === option.dataset.promptId) : null;
  $("#prompt").value = prompt ? await expandPromptTemplate(prompt.content) : option.dataset.usage;
  resizePrompt(); saveDraft(); closeCommandPicker(); $("#prompt").focus();
  $("#prompt").setSelectionRange($("#prompt").value.length, $("#prompt").value.length);
}
async function expandPromptTemplate(content) {
  let clipboard = "";
  if (content.includes("{{clipboard}}")) { try { clipboard = await navigator.clipboard.readText() } catch { toast("Clipboard access was denied") } }
  return content.replaceAll("{{workspace}}", state.workspace || "").replaceAll("{{date}}", new Date().toLocaleDateString()).replaceAll("{{clipboard}}", clipboard);
}
function moveCommandSelection(delta) {
  const options = $$('.command-option'); if (!options.length) return;
  state.pickerIndex = (state.pickerIndex + delta + options.length) % options.length;
  options.forEach((option, index) => option.classList.toggle("focused", index === state.pickerIndex));
  options[state.pickerIndex].scrollIntoView({ block: "nearest" });
}
function openCommandPicker() { renderCommandPicker(); $("#command-picker").classList.remove("hidden") }
function closeCommandPicker() { $("#command-picker").classList.add("hidden"); state.pickerMode = null; clearTimeout(state.mentionTimer) }
async function refreshModels() { if (!state.settings.onboardingComplete) return false; try { state.settings = await api("/models"); renderModelSelect(); syncControls(); return true } catch (error) { toast(error.message); return false } }
async function openModelPicker() { if ($("#model-button").disabled) return; await refreshModels(); $("#model-search").value = ""; renderModelPicker(); const picker = $("#model-picker"); const button = $("#model-button"); const rect = button.getBoundingClientRect(); picker.classList.remove("hidden"); picker.style.right = `${Math.max(12, innerWidth - rect.right)}px`; picker.style.bottom = `${innerHeight - rect.top + 7}px`; button.setAttribute("aria-expanded", "true"); $("#model-search").focus() }
function closeModelPicker() { $("#model-picker").classList.add("hidden"); $("#model-button").setAttribute("aria-expanded", "false") }
function toggleModelPicker() { if ($("#model-picker").classList.contains("hidden")) openModelPicker(); else closeModelPicker() }
async function selectModel(model) { if (!model || model === state.settings.model) { closeModelPicker(); $("#prompt").focus(); return } try { state.settings = await api("/settings/model", { method: "PATCH", body: JSON.stringify({ model }) }); syncControls(); closeModelPicker(); $("#prompt").focus(); toast(`Model changed to ${model}`) } catch (error) { toast(error.message) } }
function providerName(value) { return state.bootstrap?.providers.find(p => p.value === value)?.label || value }
function shortPath(path) { if (!path) return "Select workspace"; const parts = path.split(/[\\/]/).filter(Boolean); return parts.at(-1) || path }
function renderConversationRow(c) {
  const tags = (c.tags || []).length ? `<span class="row-tags">${c.tags.map(tag => `#${escapeHtml(tag)}`).join(" ")}</span>` : "";
  return `<div class="conversation-row" draggable="${!state.showArchived}" data-drag-id="${c.id}"><button class="conversation-item ${c.id === state.active?.id ? "active" : ""} ${c.status}" data-id="${c.id}"><span class="status-chip"></span><span><strong>${escapeHtml(c.title)}</strong>${c.snippet ? `<em>${escapeHtml(c.snippet)}</em>` : ""}${tags}</span><small>${relativeTime(c.updatedAt)}</small></button><button class="quick-pin ${c.pinned ? "active" : ""}" data-pin-id="${c.id}" title="${c.pinned ? "Unpin" : "Pin"}" aria-label="${c.pinned ? "Unpin" : "Pin"} ${escapeHtml(c.title)}">⌖</button></div>`;
}
function renderSidebar() {
  const items = state.conversations;
  const group = (label, values, attrs = "") => values.length ? `<div class="conversation-group" ${attrs}>${label}</div>${values.map(renderConversationRow).join("")}` : "";
  let html;
  if (state.showArchived) {
    html = group("Archived", items);
  } else {
    const pinned = items.filter(c => c.pinned);
    const unpinned = items.filter(c => !c.pinned);
    const known = new Set(state.folders.map(folder => folder.id));
    const filtering = !!($("#chat-search").value.trim() || state.tagFilter);
    const folders = state.folders.map(folder => {
      const values = unpinned.filter(c => c.folderId === folder.id);
      if (filtering && !values.length) return "";
      const collapsed = state.collapsedFolders.has(folder.id);
      return `<div class="folder ${collapsed ? "collapsed" : ""}" data-drop-folder="${folder.id}"><div class="folder-header"><button type="button" class="folder-toggle" data-folder-toggle="${folder.id}" aria-expanded="${!collapsed}"><svg viewBox="0 0 24 24"><path d="m9 6 6 6-6 6"/></svg><span>${escapeHtml(folder.name)}</span><small>${values.length}</small></button><button type="button" class="folder-more" data-folder-menu="${folder.id}" aria-label="Folder actions for ${escapeHtml(folder.name)}">⋯</button></div><div class="folder-items">${values.map(renderConversationRow).join("") || '<div class="folder-empty">Drag tasks here</div>'}</div></div>`;
    }).join("");
    const loose = unpinned.filter(c => !c.folderId || !known.has(c.folderId));
    html = group("Pinned", pinned) + folders + (loose.length || state.folders.length ? `<div class="conversation-group" data-drop-folder="">${state.folders.length || pinned.length ? "Tasks" : "Recent"}</div>${loose.map(renderConversationRow).join("")}` : "");
  }
  $("#conversation-list").innerHTML = html || '<div class="conversation-empty">No matching tasks</div>';
  $$('.conversation-item').forEach(button => button.onclick = () => openConversation(button.dataset.id));
  $$('[data-pin-id]').forEach(button => button.onclick = event => { event.stopPropagation(); updateConversation(button.dataset.pinId, { pinned: !button.classList.contains("active") }) });
  $$('[data-folder-toggle]').forEach(button => button.onclick = () => toggleFolder(button.dataset.folderToggle));
  $$('[data-folder-menu]').forEach(button => button.onclick = event => { event.stopPropagation(); openFolderMenu(button.dataset.folderMenu, button) });
  $("#archive-view").classList.toggle("active", state.showArchived);
  $("#archive-view span").textContent = state.showArchived ? "Back to tasks" : "Archived tasks";
  renderTagFilter();
}
function renderTagFilter() {
  const filter = $("#tag-filter");
  const tags = state.tags || [];
  filter.classList.toggle("hidden", !tags.length || state.showArchived);
  filter.innerHTML = tags.map(tag => `<button type="button" class="tag-chip ${state.tagFilter === tag.name ? "active" : ""}" data-tag="${escapeHtml(tag.name)}">#${escapeHtml(tag.name)} <small>${tag.count}</small></button>`).join("");
  $$('[data-tag]').forEach(button => button.onclick = () => { state.tagFilter = state.tagFilter === button.dataset.tag ? null : button.dataset.tag; refreshConversations() });
}
function toggleFolder(id) {
  if (state.collapsedFolders.has(id)) state.collapsedFolders.delete(id); else state.collapsedFolders.add(id);
  localStorage.setItem("stemcode-collapsed-folders", JSON.stringify([...state.collapsedFolders]));
  renderSidebar();
}
async function refreshFolders() { try { state.folders = await api("/folders") } catch (error) { toast(error.message) } }
async function refreshTags() { try { state.tags = await api("/tags"); if (state.tagFilter && !state.tags.some(tag => tag.name === state.tagFilter)) state.tagFilter = null } catch { } }
async function createFolderEntry() {
  const name = window.prompt("Folder name");
  if (name === null || !name.trim()) return;
  try { const folder = await api("/folders", { method: "POST", body: JSON.stringify({ name: name.trim() }) }); state.folders.push(folder); state.folders.sort((a, b) => a.name.localeCompare(b.name)); renderSidebar(); toast(`Created ${folder.name}`) } catch (error) { toast(error.message) }
}
function openFolderMenu(id, anchor) {
  state.folderMenuId = id;
  const menu = $("#folder-menu"); const rect = anchor.getBoundingClientRect();
  menu.style.left = `${Math.min(rect.left, innerWidth - 200)}px`; menu.style.top = `${rect.bottom + 4}px`;
  menu.classList.remove("hidden"); menu.querySelector("button").focus();
}
async function runFolderAction(action) {
  const folder = state.folders.find(item => item.id === state.folderMenuId);
  $("#folder-menu").classList.add("hidden");
  if (!folder) return;
  try {
    if (action === "rename") {
      const name = window.prompt("Folder name", folder.name);
      if (name === null || !name.trim()) return;
      Object.assign(folder, await api(`/folders/${folder.id}`, { method: "PATCH", body: JSON.stringify({ name: name.trim() }) }));
    } else if (action === "delete") {
      if (!window.confirm(`Delete the folder “${folder.name}”? Its tasks are kept and moved out of the folder.`)) return;
      await api(`/folders/${folder.id}`, { method: "DELETE" });
      state.folders = state.folders.filter(item => item.id !== folder.id);
      await refreshConversations();
    }
    renderSidebar();
  } catch (error) { toast(error.message) }
}
async function moveToFolder(id, folderId) {
  const conversation = state.conversations.find(item => item.id === id);
  if (!conversation || (conversation.folderId || "") === folderId) return;
  if (await updateConversation(id, { folderId })) toast(folderId ? `Moved to ${state.folders.find(folder => folder.id === folderId)?.name}` : "Removed from folder");
}
async function refreshConversations({ quiet = false } = {}) {
  const query = [$("#chat-search").value.trim(), state.tagFilter ? `tag:${state.tagFilter}` : ""].filter(Boolean).join(" ");
  try {
    const [conversations] = await Promise.all([api(`/conversations?query=${encodeURIComponent(query)}&includeArchived=${state.showArchived}`), refreshTags()]);
    const previous = new Map(state.conversations.map(item => [item.id, item.status]));
    state.conversations = state.showArchived ? conversations.filter(item => item.archived) : conversations;
    state.lastListRefresh = Date.now();
    // Tasks in other conversations finish without an open stream; tell the user.
    for (const item of state.conversations) if (item.id !== state.active?.id && previous.has(item.id)) onStatusChange(previous.get(item.id), item.status, item);
    renderSidebar();
  } catch (error) { if (!quiet) toast(error.message) }
}
function startBackgroundRefresh() {
  setInterval(() => {
    if (document.hidden || document.querySelector(".conversation-row.dragging") || !$("#folder-menu").classList.contains("hidden")) return;
    const othersBusy = state.conversations.some(item => item.id !== state.active?.id && BUSY.includes(item.status));
    if (othersBusy || Date.now() - (state.lastListRefresh || 0) > 60000) refreshConversations({ quiet: true });
  }, 8000);
  document.addEventListener("visibilitychange", () => {
    if (document.hidden) return;
    refreshConversations({ quiet: true });
    if (state.active && (!state.eventSource || state.eventSource.readyState === EventSource.CLOSED)) connectEvents(state.active.id);
  });
}
function relativeTime(value) { const minutes = Math.max(0, Math.floor((Date.now() - new Date(value)) / 60000)); if (minutes < 1) return "now"; if (minutes < 60) return `${minutes}m`; const hours = Math.floor(minutes / 60); if (hours < 24) return `${hours}h`; return `${Math.floor(hours / 24)}d` }
function draftKey() { return `stemcode-draft:${state.active?.id || state.workspace || "new"}` }
function saveDraft() { const value = $("#prompt").value; if (value) localStorage.setItem(draftKey(), value); else localStorage.removeItem(draftKey()) }
function restoreDraft() { $("#prompt").value = localStorage.getItem(draftKey()) || ""; resizePrompt() }
// applyTheme lives in theme.js (loaded in <head> to avoid a flash of the wrong theme).
function cycleTheme() { const current = localStorage.getItem("stemcode-theme") || "system"; const next = current === "system" ? "light" : current === "light" ? "dark" : "system"; localStorage.setItem("stemcode-theme", next); applyTheme(next); toast(`Theme: ${next}`) }
async function copyEvent(sequence) { const item = state.active?.events?.find(event => Number(event.sequence) === Number(sequence)); if (!item) return; try { await navigator.clipboard.writeText(item.content || item.result || ""); toast("Copied to clipboard") } catch { toast("Clipboard access was denied") } }
async function openConversation(id) { try { saveDraft(); state.active = await api(`/conversations/${id}`); state.workspace = state.active.workspace; state.followOutput = true; resetTranscript(); loadWorkspaceProfiles(state.workspace); renderConversation({ forceBottom: true }); renderSidebar(); syncControls(); restoreDraft(); connectEvents(id); $("#sidebar").classList.remove("open"); if (typeof refreshWorkspaceTools === "function") refreshWorkspaceTools(); } catch (error) { toast(error.message) } }
async function updateConversation(id, changes) { try { const updated = await api(`/conversations/${id}`, { method: "PATCH", body: JSON.stringify(changes) }); if (state.active?.id === id) state.active = updated; await refreshConversations(); syncControls(); return updated } catch (error) { toast(error.message); return null } }
async function renameConversation() { if (!state.active) return; const title = window.prompt("Task title", state.active.title); if (title === null || !title.trim()) return; if (await updateConversation(state.active.id, { title: title.trim() })) toast("Task renamed") }
async function togglePin() { if (!state.active) return; const pinned = !state.active.pinned; if (await updateConversation(state.active.id, { pinned })) toast(pinned ? "Task pinned" : "Task unpinned") }
async function toggleArchive() { if (!state.active) return; const archived = !state.active.archived; const id = state.active.id; if (!await updateConversation(id, { archived })) return; if (archived && !state.showArchived) { state.eventSource?.close(); state.active = null; renderConversation(); syncControls() } toast(archived ? "Task archived" : "Task restored") }
function exportConversation(format = "json") { if (!state.active) return; $("#chat-menu").classList.add("hidden"); const link = document.createElement("a"); link.href = `/api/conversations/${state.active.id}/export?format=${encodeURIComponent(format)}`; link.download = ""; document.body.appendChild(link); link.click(); link.remove() }
async function deleteConversation() { if (!state.active || !window.confirm(`Delete “${state.active.title}”? This cannot be undone.`)) return; const id = state.active.id; try { await api(`/conversations/${id}`, { method: "DELETE" }); state.eventSource?.close(); state.conversations = state.conversations.filter(item => item.id !== id); state.active = null; renderConversation(); renderSidebar(); syncControls(); toast("Task deleted") } catch (error) { toast(error.message) } }
function isTranscriptNearBottom() { const transcript = $("#transcript"); return transcript.scrollHeight - transcript.scrollTop - transcript.clientHeight < 72 }
function updateJumpToLatest() { const button = $("#jump-to-latest"); if (button) button.classList.toggle("hidden", state.followOutput || !state.active) }
function scrollTranscriptToBottom(force = false) { const transcript = $("#transcript"); if (force) state.followOutput = true; if (state.followOutput) transcript.scrollTop = transcript.scrollHeight; updateJumpToLatest() }
function connectEvents(id) {
  state.eventSource?.close(); clearTimeout(state.reconnectTimer);
  const source = new EventSource(`/api/conversations/${id}/events`);
  state.eventSource = source;
  source.addEventListener("snapshot", event => {
    if (state.active?.id !== id) return;
    state.reconnectDelay = 0;
    const previousStatus = state.active.status;
    state.active = JSON.parse(event.data);
    onStatusChange(previousStatus, state.active.status, state.active);
    if (previousStatus !== state.active.status) maybeGuideTransportSelection(state.active);
    const known = state.conversations.find(c => c.id === id);
    if (known) Object.assign(known, { status: state.active.status, updatedAt: state.active.updatedAt, pinned: state.active.pinned, archived: state.active.archived, title: state.active.title, folderId: state.active.folderId, tags: state.active.tags });
    renderConversation(); renderSidebar(); syncControls();
  });
  // Streamed answer text arrives as {sequence, start, text}: the text from `start` onward.
  source.addEventListener("assistant-delta", event => {
    if (state.active?.id !== id) return;
    const update = JSON.parse(event.data);
    const item = state.active.events.find(candidate => candidate.sequence === update.sequence);
    if (!item) return;
    item.content = (item.content || "").slice(0, update.start) + update.text;
    queueDeltaRender(update.sequence);
  });
  source.onopen = () => $("#background-badge").classList.add("active");
  source.onerror = () => {
    $("#background-badge").classList.remove("active");
    // The browser retries on its own unless the server refused the stream (for example after a restart behind a proxy).
    if (source.readyState !== EventSource.CLOSED || state.eventSource !== source) return;
    const delay = Math.min(Math.max(1000, (state.reconnectDelay || 500) * 2), 30000);
    state.reconnectDelay = delay;
    state.reconnectTimer = setTimeout(async () => {
      if (state.active?.id !== id || state.eventSource !== source) return;
      try { await api(`/conversations/${id}`); connectEvents(id) }
      catch (error) {
        if (error.status === 404) { toast("This task no longer exists"); state.active = null; resetTranscript(); renderConversation(); refreshConversations(); syncControls() }
        else source.onerror();
      }
    }, delay);
  };
}
function queueDeltaRender(sequence) {
  (state.pendingDeltas ||= new Set()).add(sequence);
  if (state.deltaFrame) return;
  state.deltaFrame = requestAnimationFrame(() => {
    state.deltaFrame = null;
    const sequences = [...state.pendingDeltas]; state.pendingDeltas.clear();
    const shouldFollow = state.followOutput || isTranscriptNearBottom();
    for (const sequence of sequences) {
      const item = state.active?.events.find(candidate => candidate.sequence === sequence);
      const content = document.querySelector(`#transcript [data-sequence="${sequence}"] .content`);
      if (item && content) content.innerHTML = renderMarkdown(item.content);
      else if (item) renderConversation();
    }
    state.followOutput = shouldFollow; scrollTranscriptToBottom();
  });
}
function prettyJson(value) { try { return JSON.stringify(JSON.parse(value), null, 2) } catch { return value } }
function renderConversation({ forceBottom = false } = {}) {
  if (!state.active) { $("#empty-state").classList.remove("hidden"); $("#transcript").classList.add("hidden"); resetTranscript(); renderContext.busy = false; clearInterval(state.progressTimer); state.progressTimer = null; $("#queued-note").classList.add("hidden"); updateComposerState(); renderPromptQueue(); updateJumpToLatest(); renderModelSelect(); return }
  $("#empty-state").classList.add("hidden");
  const transcript = $("#transcript");
  const shouldFollow = forceBottom || state.followOutput || isTranscriptNearBottom();
  const previousTop = transcript.scrollTop;
  transcript.classList.remove("hidden");
  const events = [...(state.active.events || [])].sort((a, b) => Number(a.sequence) - Number(b.sequence));
  renderContext.busy = BUSY.includes(state.active.status);
  renderContext.lastAssistant = events.filter(e => e.type === "message" && e.role === "assistant").at(-1)?.sequence ?? null;
  renderContext.lastUser = events.filter(e => e.type === "message" && e.role === "user" && e.name !== "command").at(-1)?.sequence ?? null;
  analyzeTurns(events);
  renderTranscript(transcript, events, updateProgress(events));
  const busy = renderContext.busy;
  $("#queued-note").classList.toggle("hidden", !busy);
  $("#queued-note").textContent = state.active.status === "waiting-input" ? "StemCode needs your input to continue." : "This task keeps running on the server if you close this tab.";
  updateComposerState();
  renderPromptQueue();
  renderModelSelect();
  state.followOutput = shouldFollow;
  requestAnimationFrame(() => { if (state.followOutput) scrollTranscriptToBottom(); else { transcript.scrollTop = previousTop; updateJumpToLatest() } });
}
// Rendered transcript nodes keyed by event sequence. A node is rebuilt only when
// its event changes, so long transcripts are not re-parsed and re-highlighted on
// every update, and open disclosures, selections, and focus survive.
const transcriptNodes = new Map();
function resetTranscript() { transcriptNodes.clear(); resetToolModels(); const transcript = $("#transcript"); if (transcript) transcript.textContent = "" }
function eventSignature(event) {
  const sequence = Number(event.sequence);
  const content = event.content || "";
  const retry = sequence === renderContext.lastAssistant && renderContext.lastUser !== null && !renderContext.busy;
  let extra = "";
  if (event.type === "plan") extra = `${renderContext.supersededPlans.has(sequence)}:${renderContext.busy && renderContext.latestPlan === sequence}`;
  else if (event.type === "metrics") extra = (renderContext.turnEdits.get(sequence) || []).map(file => `${file.path}:${file.added}:${file.removed}:${file.action}`).join(",");
  return [event.status, content.length, content.slice(-24), (event.result || "").length, event.rating ?? "", event.feedback || "", retry, state.speakingSequence === sequence, extra].join("|");
}
// Per-turn facts that change how events render: which plan updates were replaced by a
// later one in the same turn, and which files each finished turn changed.
function analyzeTurns(events) {
  const superseded = new Set(); const turnEdits = new Map();
  let turn = []; let lastPlan = null;
  for (const event of events) {
    const sequence = Number(event.sequence);
    if (event.type === "message" && event.role === "user") { turn = []; lastPlan = null; continue }
    if (event.type === "plan") { if (lastPlan !== null) superseded.add(lastPlan); lastPlan = sequence }
    turn.push(event);
    if (event.type === "metrics") { const files = summarizeTurnEdits(turn); if (files.length) turnEdits.set(sequence, files) }
  }
  Object.assign(renderContext, { supersededPlans: superseded, turnEdits, latestPlan: lastPlan });
}
// "Working… 12s · Esc to stop", kept as the transcript's last row while a turn runs.
const progressNode = (() => {
  const node = document.createElement("div");
  node.className = "progress-row"; node.setAttribute("role", "status"); node.setAttribute("aria-live", "polite");
  node.innerHTML = '<span class="progress-spinner" aria-hidden="true"></span><span class="progress-label"></span><span class="progress-elapsed"></span><span class="progress-hint">Esc to stop</span>';
  return node;
})();
function updateProgress(events) {
  if (!renderContext.busy) { clearInterval(state.progressTimer); state.progressTimer = null; return null }
  progressNode.querySelector(".progress-label").textContent = `${describeActivity(events, state.active.status)}…`;
  progressNode.classList.toggle("waiting", state.active.status === "waiting-input");
  const started = events.findLast(e => e.type === "message" && e.role === "user")?.createdAt;
  state.turnStartedAt = started ? Math.min(Date.now(), new Date(started).getTime()) : state.turnStartedAt || Date.now();
  if (!state.progressTimer) state.progressTimer = setInterval(tickProgress, 1000);
  tickProgress();
  return progressNode;
}
function tickProgress() {
  const seconds = Math.max(0, Math.floor((Date.now() - (state.turnStartedAt || Date.now())) / 1000));
  progressNode.querySelector(".progress-elapsed").textContent = seconds < 1 ? "" : seconds < 60 ? `${seconds}s` : `${Math.floor(seconds / 60)}m ${seconds % 60}s`;
}
function renderTranscript(transcript, events, trailing = null) {
  const desired = [];
  for (const event of events) {
    const key = String(Number(event.sequence) || 0);
    const signature = eventSignature(event);
    let entry = transcriptNodes.get(key);
    if (!entry || entry.signature !== signature) {
      const template = document.createElement("template");
      template.innerHTML = renderEvent(event).trim();
      const node = template.content.firstElementChild || document.createElement("div");
      if (entry?.node) {
        // Keep disclosures the user opened or closed; others take their new default (a failed tool opens).
        entry.node.querySelectorAll("details[data-disclosure][data-touched]").forEach(previous => { const next = node.querySelector(`details[data-disclosure="${previous.dataset.disclosure}"]`); if (next) { next.open = previous.open; next.dataset.touched = "1" } });
        if (entry.node.isConnected) entry.node.replaceWith(node);
      }
      entry = { signature, node };
      transcriptNodes.set(key, entry);
    }
    desired.push(entry.node);
  }
  if (trailing) desired.push(trailing);
  let cursor = transcript.firstChild;
  for (const node of desired) { if (node === cursor) { cursor = cursor.nextSibling; continue } transcript.insertBefore(node, cursor) }
  while (cursor) { const next = cursor.nextSibling; cursor.remove(); cursor = next }
  if (transcriptNodes.size > desired.length) { const keep = new Set(events.map(event => String(Number(event.sequence) || 0))); for (const key of transcriptNodes.keys()) if (!keep.has(key)) transcriptNodes.delete(key) }
}
const renderContext = { lastAssistant: null, lastUser: null, busy: false, supersededPlans: new Set(), turnEdits: new Map(), latestPlan: null };
function messageActions(event, role, sequence) {
  const buttons = [`<button type="button" data-copy-sequence="${sequence}" title="Copy message">Copy</button>`];
  if (role === "user") {
    buttons.push(`<button type="button" data-edit-sequence="${sequence}" title="Edit and resend this prompt">Edit</button>`);
  } else if (event.name !== "command-result") {
    const speaking = state.speakingSequence === sequence;
    buttons.push(`<button type="button" data-speak-sequence="${sequence}" title="${speaking ? "Stop reading" : "Read aloud"}">${speaking ? "Stop" : "Read aloud"}</button>`);
    buttons.push(`<button type="button" class="rate ${event.rating === 1 ? "active" : ""}" data-rate-sequence="${sequence}" data-rating="1" title="Good response" aria-pressed="${event.rating === 1}">&#128077;</button>`);
    buttons.push(`<button type="button" class="rate ${event.rating === -1 ? "active" : ""}" data-rate-sequence="${sequence}" data-rating="-1" title="${event.feedback ? `Bad response: ${escapeHtml(event.feedback)}` : "Bad response"}" aria-pressed="${event.rating === -1}">&#128078;</button>`);
    if (sequence === renderContext.lastAssistant && renderContext.lastUser !== null && !renderContext.busy) buttons.push(`<button type="button" data-retry="true" title="Send the last prompt again">Retry</button>`);
  }
  const time = event.createdAt ? new Date(event.createdAt) : null;
  const stamp = time ? `<time datetime="${escapeHtml(event.createdAt)}" title="${escapeHtml(time.toLocaleString())}">${time.toLocaleTimeString([], { hour: "2-digit", minute: "2-digit" })}</time>` : "";
  return `<div class="message-actions">${buttons.join("")}${stamp}</div>`;
}
function renderMetrics(event, sequence) {
  let data; try { data = JSON.parse(event.content || "{}") } catch { return "" }
  const compact = value => value >= 1000 ? `${(value / 1000).toFixed(value >= 10000 ? 0 : 1)}k` : String(value ?? 0);
  const parts = [`${((data.elapsedMs || 0) / 1000).toFixed(1)}s`, `~${compact(data.inputTokens)} in`, `~${compact(data.outputTokens)} out`];
  if (data.cachedInputTokens) parts.push(`${compact(data.cachedInputTokens)} cached`);
  if (data.toolRounds) parts.push(`${data.toolRounds} tool round${data.toolRounds === 1 ? "" : "s"}`);
  if (data.retries) parts.push(`${data.retries} retr${data.retries === 1 ? "y" : "ies"}`);
  return `<div class="turn-footer" data-sequence="${sequence}"><div class="usage-row" title="${escapeHtml([data.provider, data.model].filter(Boolean).join(" · "))}">${escapeHtml(parts.join(" · "))}</div>${renderEditsSummary(renderContext.turnEdits.get(sequence))}</div>`;
}
function renderEvent(event) {
  const status = escapeHtml(event.status || "complete"); const sequence = Number(event.sequence) || 0;
  if (event.type === "message") {
    const role = event.role === "user" ? "user" : "assistant";
    const content = role === "assistant" ? renderMarkdown(event.content) : escapeHtml(event.content);
    let attachments = "";
    if (role === "user" && event.data) { try { attachments = JSON.parse(event.data).map(item => `<span class="message-attachment">&#128206; ${escapeHtml(item.name)}</span>`).join("") } catch { } }
    return `<article class="message ${role} ${status}" data-sequence="${sequence}">${role === "assistant" ? '<div class="message-label">StemCode</div>' : ""}<div class="${role === "user" ? `bubble${/^\s*!/.test(event.content || "") ? " shell" : ""}` : "content markdown-body"}">${content}${attachments ? `<div class="message-attachments">${attachments}</div>` : ""}</div>${messageActions(event, role, sequence)}</article>`;
  }
  if (event.type === "metrics") return renderMetrics(event, sequence);
  // A successful plan update is shown by the plan checklist itself.
  if (event.type === "tool" && event.name === "update_plan" && event.status === "complete") return `<div class="hidden" data-sequence="${sequence}"></div>`;
  if (event.type === "tool") return renderToolCard(event, sequence, status);
  if (event.type === "tool-result") return renderLegacyToolResult(event, sequence, status);
  if (event.type === "interaction") return renderInteraction(event, sequence, status);
  if (event.type === "reasoning") return `<article class="reasoning-card" data-sequence="${sequence}"><details data-disclosure="reasoning-${sequence}"><summary><span class="thinking-icon">&#10022;</span><span>Thinking</span><span class="disclosure-chevron">&rsaquo;</span></summary><div class="reasoning-content markdown-body">${renderMarkdown(event.content)}</div></details></article>`;
  if (event.type === "plan") return renderContext.supersededPlans.has(sequence) ? `<div class="hidden" data-sequence="${sequence}"></div>` : renderPlanCard(event, sequence, renderContext.busy && renderContext.latestPlan === sequence);
  return `<div class="status-row ${status}" data-sequence="${sequence}">${escapeHtml(event.content)}</div>`;
}
function lastEvent(predicate) { return [...(state.active?.events || [])].sort((a, b) => Number(b.sequence) - Number(a.sequence)).find(predicate) }
function editPrompt(sequence) {
  const item = sequence == null ? lastEvent(e => e.type === "message" && e.role === "user") : state.active?.events?.find(e => Number(e.sequence) === Number(sequence));
  if (!item) return;
  $("#prompt").value = item.content; resizePrompt(); saveDraft(); $("#prompt").focus();
  $("#prompt").setSelectionRange(item.content.length, item.content.length);
  toast("Edit the prompt, then send it as a new turn");
}
async function retryLast() {
  if (!state.active) return;
  try { state.followOutput = true; await api(`/conversations/${state.active.id}/retry`, { method: "POST" }); state.active.status = "queued"; renderConversation(); renderSidebar() } catch (error) { toast(error.message) }
}
async function rateEvent(sequence, rating, feedback = undefined) {
  if (!state.active) return;
  const item = state.active.events.find(e => Number(e.sequence) === Number(sequence));
  if (!item) return;
  const next = item.rating === rating && feedback === undefined ? null : rating;
  try {
    const updated = await api(`/conversations/${state.active.id}/events/${sequence}`, { method: "PATCH", body: JSON.stringify({ rating: next, feedback: feedback === undefined ? (next === item.rating ? item.feedback : null) : feedback }) });
    Object.assign(item, updated); renderConversation();
    if (next === -1 && feedback === undefined) openFeedback(sequence);
  } catch (error) { toast(error.message) }
}
const FEEDBACK_REASONS = ["Did not follow instructions", "Wrong or broken code", "Ran the wrong command", "Too slow or verbose", "Missed context", "Other"];
function openFeedback(sequence) {
  state.feedbackSequence = sequence;
  $("#feedback-reasons").innerHTML = FEEDBACK_REASONS.map(reason => `<button type="button" class="tag-chip" data-reason="${escapeHtml(reason)}">${escapeHtml(reason)}</button>`).join("");
  $$('[data-reason]').forEach(button => button.onclick = () => button.classList.toggle("active"));
  $("#feedback-text").value = "";
  $("#feedback-modal").classList.remove("hidden"); $("#feedback-text").focus();
}
function closeFeedback() { $("#feedback-modal").classList.add("hidden"); state.feedbackSequence = null }
async function submitFeedback(event) {
  event.preventDefault();
  const sequence = state.feedbackSequence; closeFeedback();
  const reasons = $$('[data-reason].active').map(button => button.dataset.reason);
  const text = [reasons.join("; "), $("#feedback-text").value.trim()].filter(Boolean).join(" — ");
  if (sequence != null && text) { await rateEvent(sequence, -1, text); toast("Feedback saved") }
}
function speakEvent(sequence) {
  if (!("speechSynthesis" in window)) { toast("Read aloud is not supported in this browser"); return }
  const wasSpeaking = state.speakingSequence === Number(sequence);
  speechSynthesis.cancel(); state.speakingSequence = null;
  if (!wasSpeaking) {
    const element = document.querySelector(`[data-sequence="${sequence}"] .content`);
    if (!element) return;
    const clone = element.cloneNode(true); clone.querySelectorAll(".code-block").forEach(block => block.replaceWith(" Code block omitted. "));
    const utterance = new SpeechSynthesisUtterance(clone.textContent.replace(/\s+/g, " ").trim());
    const voice = speechSynthesis.getVoices().find(item => item.voiceURI === prefs.voice); if (voice) utterance.voice = voice;
    utterance.onend = utterance.onerror = () => { if (state.speakingSequence === Number(sequence)) { state.speakingSequence = null; renderConversation() } };
    state.speakingSequence = Number(sequence); speechSynthesis.speak(utterance);
  }
  renderConversation();
}
async function copyText(text, message = "Copied to clipboard") { try { await navigator.clipboard.writeText(text); toast(message) } catch { toast("Clipboard access was denied") } }
function copyLastResponse() { const item = lastEvent(e => e.type === "message" && e.role === "assistant"); if (item) copyText(item.content, "Copied last response"); else toast("No response to copy") }
function copyLastCodeBlock() { const blocks = $$("#transcript .message.assistant .code-block code"); if (blocks.length) copyText(blocks.at(-1).textContent, "Copied last code block"); else toast("No code block to copy") }
function notifyStatusChange(previous, current, conversation) {
  if (!prefs.notify || !document.hidden || !("Notification" in window) || Notification.permission !== "granted" || previous === current || !conversation) return;
  const title = conversation.title;
  if (current === "waiting-input") new Notification("StemCode needs your input", { body: title, icon: "/assets/stemcode-logo.png", tag: conversation.id });
  else if (BUSY.includes(previous) && !BUSY.includes(current)) new Notification(current === "idle" ? "StemCode finished" : `StemCode task ${current}`, { body: title, icon: "/assets/stemcode-logo.png", tag: conversation.id });
}
function renderInteraction(event, sequence, status) { let data = {}; try { data = JSON.parse(event.data || "{}") } catch { } const pending = event.status === "pending"; let controls = ""; if (pending && event.name === "selection") { controls = `<div class="interaction-options">${(data.options || []).map(option => `<button type="button" data-interaction="${escapeHtml(data.requestId)}" data-option="${escapeHtml(option.id)}"><strong>${escapeHtml(option.label)}</strong>${option.description ? `<small>${escapeHtml(option.description)}</small>` : ""}</button>`).join("")}</div>` } else if (pending) { controls = `<form class="interaction-text" data-interaction-form="${escapeHtml(data.requestId)}"><input name="value" type="${event.name === "secret" ? "password" : "text"}" value="${escapeHtml(data.defaultValue || "")}" autocomplete="${event.name === "secret" ? "new-password" : "off"}" required><button type="submit">Submit</button></form>` } const cancel = pending && data.allowCancellation ? `<button type="button" class="interaction-cancel" data-interaction="${escapeHtml(data.requestId)}" data-cancel="true">Cancel</button>` : ""; return `<article class="interaction-card ${status}" data-sequence="${sequence}"><div class="interaction-heading"><span>&#10067;</span><div><strong>${escapeHtml(event.content)}</strong>${data.description ? `<p>${escapeHtml(data.description)}</p>` : ""}</div></div>${pending ? controls + cancel : `<div class="interaction-result">${escapeHtml(event.result || "Completed")}</div>`}</article>` }
function renderLegacyToolResult(event, sequence, status) { return `<article class="activity-card tool-card ${status}" data-sequence="${sequence}"><details data-disclosure="tool-result-${sequence}" ${status === "error" ? "open" : ""}><summary class="activity-title"><span class="activity-status"></span><span class="activity-name">${escapeHtml(event.name || "Tool result")}</span><span class="activity-state">${status === "error" ? "Failed" : "Done"}</span><span class="disclosure-chevron">&rsaquo;</span></summary><div class="activity-section"><span>Output</span><pre>${escapeHtml(prettyJson(event.content))}</pre></div></details></article>` }
function clearComposer() { $("#prompt").value = ""; localStorage.removeItem(draftKey()); state.attachments = []; renderAttachments(); closeCommandPicker(); resizePrompt(); updateComposerState() }
async function submitToConversation(id, content, attachments) {
  const endpoint = content.trim().startsWith("/") ? "commands" : "messages";
  const body = endpoint === "commands" ? { command: content.trim() } : { content: content.trim(), attachments: attachments.map(({ name, mediaType, contentBase64, textContent }) => ({ name, mediaType, contentBase64, textContent })) };
  await api(`/conversations/${id}/${endpoint}`, { method: "POST", body: JSON.stringify(body) });
}
async function sendPrompt(content) {
  if (!content.trim() || state.sending) return;
  if (!state.settings.onboardingComplete) { openSettings(); return }
  if (!state.workspace) { openWorkspace(); return }
  const maxLength = state.bootstrap?.limits?.maxPromptLength || 200000;
  if (content.length > maxLength) { toast(`Messages may not exceed ${maxLength.toLocaleString()} characters`); return }
  rememberPrompt(content.trim());
  // Busy? Queue it like the VS Code chat does; the queue drains when the turn finishes.
  if (state.active && BUSY.includes(state.active.status) && state.active.workspace === state.workspace) {
    const queue = state.queues.get(state.active.id) || [];
    if (queue.length >= 10) { toast("At most 10 prompts can be queued"); return }
    queue.push({ content: content.trim(), attachments: [...state.attachments] });
    state.queues.set(state.active.id, queue);
    clearComposer(); renderPromptQueue();
    return;
  }
  state.sending = true; $("#send-button").disabled = true;
  try {
    if (!state.active || state.active.workspace !== state.workspace) { const created = await api("/conversations", { method: "POST", body: JSON.stringify({ workspace: state.workspace, title: titleFromPrompt(content) }) }); state.active = created; state.workspace = created.workspace; state.conversations.unshift({ id: created.id, title: created.title, workspace: created.workspace, status: "idle", updatedAt: created.updatedAt, pinned: false, archived: false, folderId: null, tags: [] }); connectEvents(created.id) }
    await submitToConversation(state.active.id, content, state.attachments);
    clearComposer(); state.active.status = "queued"; renderConversation(); renderSidebar();
  } catch (error) { toast(error.message) } finally { state.sending = false; syncControls() }
}

// ---- Prompt queue (prompts typed while a turn runs) ----
function renderPromptQueue() {
  const element = $("#prompt-queue");
  const queue = state.active ? state.queues.get(state.active.id) || [] : [];
  element.classList.toggle("hidden", !queue.length);
  if (!queue.length) { element.innerHTML = ""; return }
  // A stopped or failed turn pauses the queue instead of firing the next prompt into it.
  const paused = !BUSY.includes(state.active.status) && !state.draining.has(state.active.id);
  element.innerHTML = queue.map((item, index) => `<div class="prompt-queue-item"><span class="prompt-queue-badge">${index === 0 ? "Next" : "Queued"}</span><span class="prompt-queue-text" title="${escapeHtml(item.content)}">${escapeHtml(item.content)}</span>${item.attachments.length ? `<small>&#128206; ${item.attachments.length}</small>` : ""}<button type="button" data-queue-edit="${index}" title="Move back to the composer">Edit</button><button type="button" data-queue-remove="${index}" aria-label="Remove from queue" title="Remove from queue">&times;</button></div>`).join("")
    + (paused ? `<div class="prompt-queue-paused"><span>Queue paused because the last turn did not finish.</span><button type="button" data-queue-resume>Send next</button><button type="button" data-queue-clear>Clear</button></div>` : "");
}
async function drainQueue(id) {
  const queue = state.queues.get(id);
  if (!queue?.length || state.draining.has(id)) return;
  state.draining.add(id);
  const next = queue.shift();
  try {
    // The server reports "idle" a moment before the job's lane is released; retry that window.
    for (let attempt = 0; ; attempt++) {
      try { await submitToConversation(id, next.content, next.attachments); break }
      catch (error) { if (error.status !== 409 || attempt >= 4) throw error; await new Promise(resolve => setTimeout(resolve, 300 * (attempt + 1))) }
    }
    const known = state.conversations.find(item => item.id === id); if (known) known.status = "queued";
    if (state.active?.id === id) { state.active.status = "queued"; state.followOutput = true; renderConversation() }
    renderSidebar();
  } catch (error) { queue.unshift(next); toast(`Could not send the queued prompt: ${error.message}`) }
  finally { state.draining.delete(id); if (!queue.length) state.queues.delete(id); renderPromptQueue() }
}
function onStatusChange(previous, current, conversation) {
  notifyStatusChange(previous, current, conversation);
  if (conversation && BUSY.includes(previous) && current === "idle") drainQueue(conversation.id);
  else if (conversation?.id === state.active?.id) renderPromptQueue();
}
function updateComposerState() {
  const busy = renderContext.busy && !!state.active;
  const hasText = !!$("#prompt").value.trim();
  // While busy: an empty composer offers Stop, a typed one offers Queue.
  $("#stop-button").classList.toggle("hidden", !busy);
  $("#send-button").classList.toggle("hidden", busy && !hasText);
  $("#send-button").title = busy ? "Queue message" : "Send message";
  $("#send-button").setAttribute("aria-label", busy ? "Queue message" : "Send message");
  $("#prompt").placeholder = busy ? "Queue a follow-up… (Esc to stop)" : "Message StemCode… (@ to mention a file, / for commands)";
}

// ---- Prompt history (↑/↓ in the composer) ----
const promptHistory = (() => { try { return JSON.parse(localStorage.getItem("stemcode-prompt-history") || "[]") } catch { return [] } })();
let historyIndex = -1; let historyDraft = "";
function rememberPrompt(text) {
  if (promptHistory.at(-1) !== text) { promptHistory.push(text); while (promptHistory.length > 50) promptHistory.shift(); try { localStorage.setItem("stemcode-prompt-history", JSON.stringify(promptHistory)) } catch { } }
  historyIndex = -1; historyDraft = "";
}
function recallHistory(direction) {
  if (!promptHistory.length || (historyIndex === -1 && direction > 0)) return false;
  if (historyIndex === -1) { historyDraft = $("#prompt").value; historyIndex = promptHistory.length - 1 }
  else historyIndex += direction;
  const prompt = $("#prompt");
  if (historyIndex >= promptHistory.length) { historyIndex = -1; prompt.value = historyDraft }
  else { historyIndex = Math.max(0, historyIndex); prompt.value = promptHistory[historyIndex] }
  resizePrompt(); updateComposerState();
  prompt.setSelectionRange(prompt.value.length, prompt.value.length);
  return true;
}
async function stopActive() { if (!state.active || !BUSY.includes(state.active.status)) return; try { await api(`/conversations/${state.active.id}/stop`, { method: "POST" }); toast("Stopping…") } catch (error) { toast(error.message) } }

// ---- @file mentions ----
const fileSearchCache = new Map();
function detectMention() {
  const prompt = $("#prompt");
  const match = /(^|\s)@([^\s@]*)$/.exec(prompt.value.slice(0, prompt.selectionStart ?? prompt.value.length));
  return match ? match[2] : null;
}
function updateMentionPicker() {
  const query = detectMention();
  if (query === null || !state.workspace) { if (state.pickerMode === "file") closeCommandPicker(); return false }
  state.pickerMode = "file"; state.mentionQuery = query;
  const key = `${state.workspace}\n${query}`;
  const cached = fileSearchCache.get(key);
  if (cached && Date.now() - cached.at < 30000) renderFilePicker(cached.files);
  else {
    if (!cached) renderFilePicker(null);
    clearTimeout(state.mentionTimer);
    state.mentionTimer = setTimeout(async () => {
      try {
        const files = await api(`/files?workspace=${encodeURIComponent(state.workspace)}&query=${encodeURIComponent(query)}`);
        if (fileSearchCache.size > 200) fileSearchCache.clear();
        fileSearchCache.set(key, { files, at: Date.now() });
        if (state.pickerMode === "file" && state.mentionQuery === query) renderFilePicker(files);
      } catch { if (state.pickerMode === "file") renderFilePicker([]) }
    }, 120);
  }
  $("#command-picker").classList.remove("hidden");
  return true;
}
function renderFilePicker(files) {
  $("#command-picker-title").textContent = "Files"; $("#command-picker-subtitle").textContent = "Insert a workspace path";
  $("#command-list").innerHTML = files === null ? '<div class="model-empty">Searching…</div>' : files.length ? files.map(path => { const slash = path.lastIndexOf("/"); return `<button type="button" class="command-option file-option" data-file-path="${escapeHtml(path)}">${toolIcon("file", "file-option-icon")}<span><strong>${escapeHtml(path.slice(slash + 1))}</strong><small>${escapeHtml(slash > 0 ? path.slice(0, slash) : "")}</small></span></button>` }).join("") : '<div class="model-empty">No matching files</div>';
  state.pickerIndex = files?.length ? 0 : -1;
  $$('.command-option').forEach((option, index) => { option.classList.toggle("focused", index === state.pickerIndex); option.onmousedown = event => { event.preventDefault(); chooseCommandOption(option) } });
}
function insertMention(path) {
  // Insert the bare path like VS Code does: a leading "@name" would be read as a subagent mention.
  const prompt = $("#prompt"); const caret = prompt.selectionStart ?? prompt.value.length;
  const before = prompt.value.slice(0, caret).replace(/@[^\s@]*$/, `${path} `);
  prompt.value = before + prompt.value.slice(caret);
  prompt.focus(); prompt.setSelectionRange(before.length, before.length);
  closeCommandPicker(); resizePrompt(); saveDraft(); updateComposerState();
}
function fileToAttachment(file) { return new Promise((resolve, reject) => { const reader = new FileReader(); reader.onerror = () => reject(new Error(`Could not read ${file.name}`)); reader.onload = () => { const result = String(reader.result || ""); resolve({ name: file.name, mediaType: file.type || "application/octet-stream", contentBase64: result.slice(result.indexOf(",") + 1) }) }; reader.readAsDataURL(file) }) }
async function addAttachments(files) { const incoming = [...files]; if (state.attachments.length + incoming.length > 10) { toast("A message can contain at most 10 attachments"); return } const total = [...state.attachments.map(item => item.size || 0), ...incoming.map(file => file.size)].reduce((sum, size) => sum + size, 0); if (total > 20 * 1024 * 1024) { toast("Attachments may not exceed 20 MB"); return } try { const items = await Promise.all(incoming.map(fileToAttachment)); state.attachments.push(...items.map((item, index) => ({ ...item, size: incoming[index].size }))); renderAttachments() } catch (error) { toast(error.message) } }
function renderAttachments() { const tray = $("#attachment-tray"); tray.classList.toggle("hidden", state.attachments.length === 0); tray.innerHTML = state.attachments.map((item, index) => `<span class="attachment-chip">${item.mediaType.startsWith("image/") ? `<img src="data:${escapeHtml(item.mediaType)};base64,${item.contentBase64}" alt="">` : ""}<span>${item.mediaType.startsWith("image/") ? "" : "&#128206; "}${escapeHtml(item.name)}</span><button type="button" data-remove-attachment="${index}" aria-label="Remove ${escapeHtml(item.name)}">&times;</button></span>`).join(""); $$('[data-remove-attachment]').forEach(button => button.onclick = () => { state.attachments.splice(Number(button.dataset.removeAttachment), 1); renderAttachments() }) }
async function resolveInteraction(requestId, optionId = null, text = null, cancel = false) { if (!state.active) return; try { await api(`/conversations/${state.active.id}/interactions`, { method: "POST", body: JSON.stringify({ requestId, optionId, text, cancel }) }) } catch (error) { toast(error.message) } }
function titleFromPrompt(prompt) { return prompt.replace(/^\//, "").trim().split(/\s+/).slice(0, 7).join(" ").slice(0, 64) || "New task" }
function openWorkspace() { state.browsePath = state.workspace || state.bootstrap.roots[0]?.path; state.browseSelection = state.browsePath; $("#workspace-modal").classList.remove("hidden"); loadDirectory() }
async function loadDirectory() { try { const listing = await api(`/workspaces?path=${encodeURIComponent(state.browsePath || "")}&showHidden=${$("#show-hidden").checked}`); state.browsePath = listing.path; state.browseSelection = listing.path; $("#directory-path").textContent = listing.path; let html = listing.parent ? `<button class="directory-row" data-path="${escapeHtml(listing.parent)}" data-nav="true"><svg viewBox="0 0 24 24"><path d="m15 18-6-6 6-6"/></svg><span>Parent directory</span></button>` : ""; html += listing.entries.map(entry => `<button class="directory-row" data-path="${escapeHtml(entry.path)}"><svg viewBox="0 0 24 24"><path d="M3 7h6l2 2h10v10H3z"/></svg><span>${escapeHtml(entry.name)}</span></button>`).join(""); $("#directory-list").innerHTML = html || '<div class="directory-empty">No directories here</div>'; $$('.directory-row').forEach(row => { row.onclick = () => { if (row.dataset.nav) { state.browsePath = row.dataset.path; loadDirectory(); return } $$('.directory-row').forEach(x => x.classList.remove("selected")); row.classList.add("selected"); state.browseSelection = row.dataset.path }; row.ondblclick = () => { state.browsePath = row.dataset.path; loadDirectory() } }) } catch (error) { toast(error.message) } }
async function createFolder() { const name = window.prompt("New folder name"); if (name === null) return; const folderName = name.trim(); if (!folderName) { toast("Enter a folder name"); return } try { const folder = await api("/workspaces", { method: "POST", body: JSON.stringify({ path: state.browsePath, name: folderName }) }); await loadDirectory(); const row = $$('.directory-row').find(item => item.dataset.path === folder.path); if (row) { $$('.directory-row').forEach(item => item.classList.remove("selected")); row.classList.add("selected"); row.scrollIntoView({ block: "nearest" }); state.browseSelection = folder.path } toast(`Created ${folder.name}`) } catch (error) { toast(error.message) } }
function chooseWorkspace() { state.workspace = state.browseSelection || state.browsePath; $("#workspace-modal").classList.add("hidden"); loadWorkspaceProfiles(state.workspace); syncControls(); if (state.active?.workspace !== state.workspace) { state.active = null; state.eventSource?.close(); renderConversation(); renderSidebar() } if (typeof refreshWorkspaceTools === "function") refreshWorkspaceTools(); }
const transportGuidanceSeen = new Set();
function maybeGuideTransportSelection(conversation) {
  if (state.settings?.openAiTransport !== "Auto" || BUSY.includes(conversation.status)) return;
  const lastUser = (conversation.events || []).filter(e => e.type === "message" && e.role === "user").at(-1);
  const failure = (conversation.events || []).filter(e => Number(e.sequence) > Number(lastUser?.sequence ?? -1) &&
    typeof e.content === "string" && e.content.includes("Neither API endpoint was accepted. Select Responses or Chat Completions manually in provider settings.")).at(-1);
  if (!failure) return;
  const key = conversation.id + ":" + failure.sequence;
  if (transportGuidanceSeen.has(key)) return;
  transportGuidanceSeen.add(key);
  const dialog = document.createElement("dialog");
  dialog.setAttribute("aria-label", "Select API transport");
  dialog.innerHTML = '<form method="dialog"><h2>Automatic API detection failed</h2><p>Neither endpoint was accepted. Select the API supported by your provider.</p><label><input type="radio" name="transport" value="Responses" checked> Responses API</label><p><label><input type="radio" name="transport" value="ChatCompletions"> Chat Completions API</label></p><button value="cancel">Cancel</button> <button value="choose">Continue to settings</button></form>';
  dialog.addEventListener("close", () => {
    const choice = dialog.querySelector("input:checked")?.value;
    const accepted = dialog.returnValue === "choose";
    dialog.remove();
    if (!accepted || state.active?.id !== conversation.id || state.settings?.openAiTransport !== "Auto") return;
    openSettings();
    const select = $("#transport-select");
    select.value = choice;
    $("#settings-status").textContent = "Confirm by saving settings, then retry the request.";
    select.focus();
  }, { once: true });
  document.body.append(dialog);
  dialog.showModal();
}
function openSettings() { $("#settings-modal").classList.remove("hidden"); populateSettings() }
function closeSettings() { if (state.settings.onboardingComplete) $("#settings-modal").classList.add("hidden") }
function providerChanged() {
  const provider = state.bootstrap.providers.find(p => p.value === $("#provider-select").value);
  if (!provider) return;
  $("#base-url-input").placeholder = provider.defaultBaseUrl || "Required for OpenAI-compatible providers";
  $("#transport-row").classList.toggle("hidden", !provider.supportsTransport);
  const sameProvider = provider.value === state.settings.provider;
  $("#api-key-input").placeholder = !provider.requiresApiKey ? "Not required for local providers" : sameProvider && state.settings.hasApiKey ? "Leave blank to keep the saved key" : "Required";
}
async function saveSettings(event) {
  event.preventDefault();
  const provider = state.bootstrap.providers.find(p => p.value === $("#provider-select").value);
  const apiKey = $("#api-key-input").value.trim();
  const previous = state.settings;
  const sameProvider = provider?.value === previous.provider;
  if (provider?.requiresApiKey && !apiKey && !(sameProvider && previous.hasApiKey)) { $("#settings-status").textContent = `Enter an API key for ${provider.label}.`; $$('.settings-nav>button[data-section="provider"]')[0].click(); $("#api-key-input").focus(); return }
  const payload = { provider: $("#provider-select").value, model: previous.model, apiKey: apiKey || null, baseUrl: $("#base-url-input").value.trim() || null, profile: $("#settings-profile").value, thinkingMode: $("#thinking-select").value, reasoningEffort: $("#settings-reasoning").value, autoApproveTools: $("#auto-approve").checked, productTelemetry: $("#telemetry").checked, showReasoning: $("#show-reasoning").checked, customInstructions: $("#custom-instructions").value, openAiTransport: $("#transport-select").value };
  $("#settings-status").textContent = "Saving…";
  try {
    state.settings = await api("/settings", { method: "PUT", body: JSON.stringify(payload) });
    $("#api-key-input").value = "";
    syncAgentSelects(); syncControls();
    // A new provider, endpoint, or key needs its own model list.
    if (!sameProvider || apiKey || (previous.baseUrl || "") !== (state.settings.baseUrl || "") || previous.openAiTransport !== state.settings.openAiTransport) {
      $("#settings-status").textContent = "Saved. Loading models…";
      if (!await refreshModels()) { $("#settings-status").textContent = "Saved, but the provider's model list could not be loaded. Check the key and base URL."; return }
    }
    $("#settings-status").textContent = "Saved";
    setTimeout(closeSettings, 350);
  } catch (error) { $("#settings-status").textContent = error.message }
}
function populateAgentOptions(profiles) {
  const list = profiles?.length ? profiles : state.bootstrap?.profiles || [];
  const current = state.settings?.profile;
  const options = list.some(p => p.name === current) || !current ? list : [...list, { name: current, description: "Current profile" }];
  const html = options.map(p => `<option value="${escapeHtml(p.name)}" title="${escapeHtml(p.description || "")}">${escapeHtml(p.name.charAt(0).toUpperCase() + p.name.slice(1))}</option>`).join("");
  $("#profile-select").innerHTML = html; $("#settings-profile").innerHTML = html;
  const efforts = state.bootstrap?.reasoningEfforts || [];
  if (efforts.length) { const effortHtml = efforts.map(value => `<option value="${escapeHtml(value)}">${escapeHtml(value === "xhigh" ? "XHigh" : value.charAt(0).toUpperCase() + value.slice(1))}</option>`).join(""); $("#reasoning-select").innerHTML = effortHtml; $("#settings-reasoning").innerHTML = effortHtml }
  syncAgentSelects();
}
function syncAgentSelects() { const s = state.settings; if (!s) return; $("#profile-select").value = s.profile; $("#settings-profile").value = s.profile; $("#reasoning-select").value = s.reasoningEffort; $("#settings-reasoning").value = s.reasoningEffort }
async function loadWorkspaceProfiles(workspace) {
  if (!workspace || state.profilesWorkspace === workspace) return;
  state.profilesWorkspace = workspace;
  try { populateAgentOptions(await api(`/profiles?workspace=${encodeURIComponent(workspace)}`)) } catch { populateAgentOptions(state.bootstrap.profiles) }
}
async function updateAgentPreference(changes, label) {
  try { state.settings = await api("/settings/agent", { method: "PATCH", body: JSON.stringify(changes) }); toast(label) } catch (error) { toast(error.message) }
  syncAgentSelects(); syncControls();
}
function resizePrompt() { const area = $("#prompt"); area.style.height = "auto"; area.style.height = `${Math.min(area.scrollHeight, 180)}px` }
const SETTINGS_INTRO = {
  provider: "Configure provider credentials and connection details.",
  agent: "Choose the default profile, thinking, and reasoning behavior.",
  personalization: "Standing instructions the agent follows in every task.",
  prompts: "Reusable prompts you can insert from the / picker.",
  interface: "Layout, input, read-aloud, and notification preferences.",
  permissions: "Control which tool calls run without asking.",
  about: "How this server runs StemCode jobs."
};

// ---- Interface preferences (browser-local) ----
function applyPrefs() {
  const root = document.documentElement;
  root.dataset.width = prefs.width; root.dataset.font = prefs.font;
  root.classList.toggle("wrap-code", !!prefs.wrap); root.classList.toggle("hide-usage", !prefs.usage);
  $("#prompt").placeholder = BUSY.includes(state.active?.status) ? "StemCode is working..." : "Message StemCode...";
}
function populatePrefs() {
  $("#pref-send-key").value = prefs.sendKey; $("#pref-width").value = prefs.width; $("#pref-font").value = prefs.font;
  $("#pref-notify").checked = !!prefs.notify; $("#pref-wrap").checked = !!prefs.wrap; $("#pref-usage").checked = !!prefs.usage;
  populateVoices();
}
function populateVoices() {
  if (!("speechSynthesis" in window)) { $("#pref-voice").disabled = true; return }
  const voices = speechSynthesis.getVoices();
  $("#pref-voice").innerHTML = '<option value="">Browser default</option>' + voices.map(voice => `<option value="${escapeHtml(voice.voiceURI)}">${escapeHtml(voice.name)} (${escapeHtml(voice.lang)})</option>`).join("");
  $("#pref-voice").value = voices.some(voice => voice.voiceURI === prefs.voice) ? prefs.voice : "";
}
async function savePref(key, value) {
  if (key === "notify" && value) {
    if (!("Notification" in window)) { toast("Notifications are not supported in this browser"); $("#pref-notify").checked = false; return }
    if (Notification.permission !== "granted" && await Notification.requestPermission() !== "granted") { toast("Notification permission was not granted"); $("#pref-notify").checked = false; return }
  }
  prefs[key] = value;
  localStorage.setItem("stemcode-prefs", JSON.stringify(prefs));
  applyPrefs();
}

// ---- Prompt library ----
function renderPromptLibrary() {
  const library = $("#prompt-library");
  library.innerHTML = state.prompts.length ? state.prompts.map(prompt => `<div class="prompt-entry ${state.editingPromptId === prompt.id ? "editing" : ""}"><div><strong>/${escapeHtml(prompt.command)}</strong><span>${escapeHtml(prompt.title)}</span><small>${escapeHtml(prompt.content.replace(/\s+/g, " ").slice(0, 140))}</small></div><div class="prompt-entry-actions"><button type="button" class="secondary-button" data-prompt-edit="${prompt.id}">Edit</button><button type="button" class="secondary-button danger" data-prompt-delete="${prompt.id}">Delete</button></div></div>`).join("") : '<div class="prompt-empty">No saved prompts yet. Add one below.</div>';
  $$('[data-prompt-edit]').forEach(button => button.onclick = () => editPromptEntry(button.dataset.promptEdit));
  $$('[data-prompt-delete]').forEach(button => button.onclick = () => deletePromptEntry(button.dataset.promptDelete));
}
function resetPromptEditor() {
  state.editingPromptId = null;
  $("#prompt-command").value = ""; $("#prompt-title").value = ""; $("#prompt-content").value = "";
  $("#prompt-save").textContent = "Add prompt"; $("#prompt-cancel-edit").classList.add("hidden");
  renderPromptLibrary();
}
function editPromptEntry(id) {
  const prompt = state.prompts.find(item => item.id === id); if (!prompt) return;
  state.editingPromptId = id;
  $("#prompt-command").value = prompt.command; $("#prompt-title").value = prompt.title; $("#prompt-content").value = prompt.content;
  $("#prompt-save").textContent = "Save changes"; $("#prompt-cancel-edit").classList.remove("hidden");
  renderPromptLibrary(); $("#prompt-content").focus();
}
async function savePromptEntry(event) {
  event.preventDefault();
  const body = JSON.stringify({ command: $("#prompt-command").value, title: $("#prompt-title").value, content: $("#prompt-content").value });
  try {
    const saved = state.editingPromptId
      ? await api(`/prompts/${state.editingPromptId}`, { method: "PUT", body })
      : await api("/prompts", { method: "POST", body });
    state.prompts = [...state.prompts.filter(item => item.id !== saved.id), saved].sort((a, b) => a.command.localeCompare(b.command));
    toast(`Saved /${saved.command}`); resetPromptEditor();
  } catch (error) { toast(error.message) }
}
async function deletePromptEntry(id) {
  const prompt = state.prompts.find(item => item.id === id);
  if (!prompt || !window.confirm(`Delete the prompt /${prompt.command}?`)) return;
  try { await api(`/prompts/${id}`, { method: "DELETE" }); state.prompts = state.prompts.filter(item => item.id !== id); if (state.editingPromptId === id) resetPromptEditor(); else renderPromptLibrary() } catch (error) { toast(error.message) }
}

// ---- Chat controls ----
function openControls() {
  if (!state.active) return;
  if (typeof closeTools === "function") closeTools();
  const active = state.active;
  $("#controls-subtitle").textContent = active.title;
  $("#controls-folder").innerHTML = '<option value="">No folder</option>' + state.folders.map(folder => `<option value="${folder.id}">${escapeHtml(folder.name)}</option>`).join("");
  $("#controls-folder").value = active.folderId || "";
  state.controlsTags = [...(active.tags || [])]; renderTagChips();
  $("#tag-suggestions").innerHTML = state.tags.map(tag => `<option value="${escapeHtml(tag.name)}">`).join("");
  $("#controls-instructions").value = active.instructions || "";
  $("#controls-status").textContent = "";
  const metrics = (active.events || []).filter(e => e.type === "metrics").map(e => { try { return JSON.parse(e.content) } catch { return {} } });
  const sum = key => metrics.reduce((total, item) => total + (item[key] || 0), 0);
  const stats = [["Workspace", active.workspace], ["Created", new Date(active.createdAt).toLocaleString()], ["Turns", String(metrics.length)], ["Estimated tokens", `${sum("inputTokens").toLocaleString()} in · ${sum("outputTokens").toLocaleString()} out`], ["Agent time", `${(sum("elapsedMs") / 1000).toFixed(1)}s`], ["Session", active.sessionId || "Not started"]];
  $("#controls-stats").innerHTML = stats.map(([label, value]) => `<div><span>${label}</span><strong title="${escapeHtml(value)}">${escapeHtml(value)}</strong></div>`).join("");
  $("#controls-panel").classList.remove("hidden");
}
function closeControls() { $("#controls-panel")?.classList.add("hidden") }
function renderTagChips() {
  $("#tag-chips").innerHTML = state.controlsTags.map((tag, index) => `<span class="tag-chip active">#${escapeHtml(tag)}<button type="button" data-remove-tag="${index}" aria-label="Remove tag ${escapeHtml(tag)}">&times;</button></span>`).join("");
  $$('[data-remove-tag]').forEach(button => button.onclick = () => { state.controlsTags.splice(Number(button.dataset.removeTag), 1); renderTagChips() });
}
function addControlsTag(value) {
  const tag = value.trim().replace(/^#/, "").split(/\s+/).join("-").toLowerCase();
  if (!tag) return;
  if (tag.length > 32) { toast("Tags may not exceed 32 characters"); return }
  if (!state.controlsTags.includes(tag)) state.controlsTags.push(tag);
  $("#tag-input").value = ""; renderTagChips();
}
async function saveControls(event) {
  event.preventDefault();
  if (!state.active) return;
  if ($("#tag-input").value.trim()) addControlsTag($("#tag-input").value);
  const updated = await updateConversation(state.active.id, { folderId: $("#controls-folder").value, tags: state.controlsTags, instructions: $("#controls-instructions").value });
  if (updated) { $("#controls-status").textContent = "Saved"; renderSidebar() }
}

// ---- Import / clone ----
async function importConversation(file) {
  if (!file) return;
  try {
    const text = await file.text();
    const imported = await api(`/conversations/import?workspace=${encodeURIComponent(state.workspace || "")}`, { method: "POST", body: text });
    await refreshConversations(); await openConversation(imported.id); toast(`Imported ${imported.title}`);
  } catch (error) { toast(error.message) }
}
async function cloneConversation() {
  $("#chat-menu").classList.add("hidden");
  if (!state.active) return;
  try { const clone = await api(`/conversations/${state.active.id}/clone`, { method: "POST" }); await refreshConversations(); await openConversation(clone.id); toast("Task cloned. The copy starts a new agent session.") } catch (error) { toast(error.message) }
}
function toggleMenu(menu, anchor) {
  if (!menu.classList.contains("hidden")) { menu.classList.add("hidden"); return }
  const rect = anchor.getBoundingClientRect();
  menu.style.top = `${rect.bottom + 6}px`; menu.style.right = `${Math.max(8, innerWidth - rect.right)}px`; menu.style.left = "auto";
  menu.classList.remove("hidden"); menu.querySelector("button")?.focus();
}

// ---- Voice input (Web Speech API) ----
function setupVoiceInput() {
  const Recognition = window.SpeechRecognition || window.webkitSpeechRecognition;
  if (!Recognition) return;
  $("#voice-button").classList.remove("hidden");
  $("#voice-button").onclick = () => {
    if (state.recognition) { state.recognition.stop(); return }
    const recognition = new Recognition();
    recognition.lang = navigator.language || "en-US"; recognition.interimResults = true; recognition.continuous = true;
    const prompt = $("#prompt"); const base = prompt.value ? prompt.value.replace(/\s*$/, " ") : "";
    recognition.onresult = event => { prompt.value = base + [...event.results].map(result => result[0].transcript).join(""); resizePrompt() };
    recognition.onerror = event => { if (event.error !== "aborted" && event.error !== "no-speech") toast(`Voice input: ${event.error}`) };
    recognition.onend = () => { state.recognition = null; $("#voice-button").classList.remove("recording"); $("#voice-button").setAttribute("aria-pressed", "false"); saveDraft() };
    state.recognition = recognition; recognition.start();
    $("#voice-button").classList.add("recording"); $("#voice-button").setAttribute("aria-pressed", "true");
  };
}
function shouldSend(event) {
  if (event.key !== "Enter" || event.isComposing) return false;
  return prefs.sendKey === "ctrl-enter" ? (event.ctrlKey || event.metaKey) : !event.shiftKey;
}
function closeOverlays() {
  closeCommandPicker(); closeModelPicker(); closeControls(); closeFeedback(); if (typeof closeTools === "function") closeTools();
  ["#chat-menu", "#folder-menu", "#shortcuts-modal"].forEach(id => $(id).classList.add("hidden"));
}
function wire() {
  $("#new-chat").onclick = () => { saveDraft(); state.active = null; state.followOutput = true; state.eventSource?.close(); state.eventSource = null; renderConversation(); renderSidebar(); syncControls(); restoreDraft(); if (typeof refreshWorkspaceTools === "function") refreshWorkspaceTools(); $("#prompt").focus() };
  $("#transcript").addEventListener("scroll", () => { state.followOutput = isTranscriptNearBottom(); updateJumpToLatest() }, { passive: true });
  $("#transcript").addEventListener("click", event => { const summary = event.target.closest("summary"); if (summary) summary.parentElement.dataset.touched = "1"; const copyText_ = event.target.closest("[data-copy-text]"); if (copyText_) { event.preventDefault(); copyText(copyText_.dataset.copyText, "Copied to clipboard"); return } const copy = event.target.closest("[data-copy-sequence]"); if (copy) { copyEvent(copy.dataset.copySequence); return } const codeCopy = event.target.closest(".code-copy"); if (codeCopy) { copyText(codeCopy.closest(".code-block").querySelector("code").textContent, "Code copied"); return } const edit = event.target.closest("[data-edit-sequence]"); if (edit) { editPrompt(edit.dataset.editSequence); return } const speak = event.target.closest("[data-speak-sequence]"); if (speak) { speakEvent(speak.dataset.speakSequence); return } const rate = event.target.closest("[data-rate-sequence]"); if (rate) { rateEvent(rate.dataset.rateSequence, Number(rate.dataset.rating)); return } if (event.target.closest("[data-retry]")) { retryLast(); return } const button = event.target.closest("[data-interaction]"); if (button) resolveInteraction(button.dataset.interaction, button.dataset.option || null, null, button.dataset.cancel === "true") });
  $("#transcript").addEventListener("submit", event => { const form = event.target.closest("[data-interaction-form]"); if (!form) return; event.preventDefault(); resolveInteraction(form.dataset.interactionForm, null, new FormData(form).get("value")) });
  $("#jump-to-latest").onclick = () => scrollTranscriptToBottom(true);
  $("#prompt-queue").addEventListener("click", event => {
    const queue = state.active ? state.queues.get(state.active.id) : null; if (!queue) return;
    const remove = event.target.closest("[data-queue-remove]"); const edit = event.target.closest("[data-queue-edit]");
    if (remove) queue.splice(Number(remove.dataset.queueRemove), 1);
    else if (edit) { const [item] = queue.splice(Number(edit.dataset.queueEdit), 1); $("#prompt").value = item.content; state.attachments = item.attachments; renderAttachments(); resizePrompt(); saveDraft(); $("#prompt").focus() }
    else if (event.target.closest("[data-queue-clear]")) queue.length = 0;
    else if (event.target.closest("[data-queue-resume]")) { drainQueue(state.active.id); return }
    else return;
    if (!queue.length) state.queues.delete(state.active.id);
    renderPromptQueue(); updateComposerState();
  });
  $("#pin-chat").onclick = togglePin; $("#archive-chat").onclick = toggleArchive; $("#rename-chat").onclick = renameConversation; $("#task-menu-button").onclick = event => toggleMenu($("#chat-menu"), event.currentTarget); $("#delete-chat").onclick = deleteConversation; $("#theme-toggle").onclick = cycleTheme;
  $("#workspace-button").onclick = openWorkspace; $("#workspace-close").onclick = $("#workspace-cancel").onclick = () => $("#workspace-modal").classList.add("hidden"); $("#workspace-open").onclick = chooseWorkspace; $("#workspace-new-folder").onclick = createFolder; $("#show-hidden").onchange = loadDirectory;
  $("#settings-button").onclick = $("#top-settings").onclick = openSettings; $("#settings-close").onclick = $("#settings-cancel").onclick = closeSettings; $("#settings-form").onsubmit = saveSettings; $("#provider-select").onchange = providerChanged;
  $$('.settings-nav>button').forEach(button => button.onclick = () => { $$('.settings-nav>button').forEach(x => x.classList.toggle("active", x === button)); $$('.settings-section').forEach(x => x.classList.toggle("hidden", x.dataset.pane !== button.dataset.section)); $("#settings-title").textContent = button.textContent; $("#settings-intro").textContent = SETTINGS_INTRO[button.dataset.section] || ""; $(".settings-footer").classList.toggle("hidden", ["prompts", "interface"].includes(button.dataset.section)) });
  $("#composer-form").onsubmit = event => { event.preventDefault(); state.followOutput = true; sendPrompt($("#prompt").value) }; $("#prompt").oninput = () => { resizePrompt(); saveDraft(); updateComposerState(); historyIndex = -1; if ($("#prompt").value.trimStart().startsWith("/") && !/\s/.test($("#prompt").value.trim())) openCommandPicker(); else if (!updateMentionPicker()) closeCommandPicker() }; $("#prompt").onkeydown = event => {
    const pickerOpen = !$("#command-picker").classList.contains("hidden");
    if (event.key === "Escape") { if (pickerOpen) closeCommandPicker(); else if (renderContext.busy) { event.preventDefault(); stopActive() } return }
    if (pickerOpen && (event.key === "ArrowDown" || event.key === "ArrowUp")) { event.preventDefault(); moveCommandSelection(event.key === "ArrowDown" ? 1 : -1); return }
    if (pickerOpen && (event.key === "Tab" || (event.key === "Enter" && state.pickerIndex >= 0))) { const options = $$('.command-option'); const option = options[Math.max(0, state.pickerIndex)]; if (option) { event.preventDefault(); chooseCommandOption(option); return } }
    const area = event.target; const collapsed = area.selectionStart === area.selectionEnd;
    if (event.key === "ArrowUp" && collapsed && (!area.value || area.selectionStart === 0 || (historyIndex !== -1 && !area.value.slice(0, area.selectionStart).includes("\n"))) && recallHistory(-1)) { event.preventDefault(); return }
    if (event.key === "ArrowDown" && collapsed && historyIndex !== -1 && !area.value.slice(area.selectionEnd).includes("\n") && recallHistory(1)) { event.preventDefault(); return }
    if (shouldSend(event)) { event.preventDefault(); state.followOutput = true; sendPrompt(event.target.value) }
  };
  $("#prompt").addEventListener("paste", event => { const files = [...(event.clipboardData?.files || [])]; if (!files.length) return; if (!event.clipboardData.getData("text")) event.preventDefault(); addAttachments(files) });
  $("#slash-button").onclick = () => { $("#prompt").value = "/"; $("#prompt").focus(); openCommandPicker() }; $("#attachment-button").onclick = () => $("#attachment-input").click(); $("#attachment-input").onchange = event => { addAttachments(event.target.files); event.target.value = "" }; $("#stop-button").onclick = stopActive;
  $("#profile-select").onchange = () => updateAgentPreference({ profile: $("#profile-select").value }, `Profile: ${$("#profile-select").value}`); $("#reasoning-select").onchange = () => updateAgentPreference({ reasoningEffort: $("#reasoning-select").value }, `Reasoning: ${$("#reasoning-select").value}`);
  $("#model-button").onclick = toggleModelPicker; $("#model-picker-close").onclick = closeModelPicker; $("#model-search").oninput = renderModelPicker; $("#model-settings-link").onclick = () => { closeModelPicker(); openSettings() };
  $("#model-picker").onkeydown = event => { const items = $$('.model-option'); const index = items.indexOf(document.activeElement); if (["ArrowDown", "ArrowUp"].includes(event.key) && items.length) { event.preventDefault(); const start = index < 0 ? (event.key === "ArrowDown" ? -1 : 0) : index; items[(start + (event.key === "ArrowDown" ? 1 : -1) + items.length) % items.length].focus() } else if (event.key === "Escape") { closeModelPicker(); $("#model-button").focus() } };
  document.addEventListener("mousedown", event => { if (!$("#model-picker").classList.contains("hidden") && !$("#model-picker").contains(event.target) && !$("#model-button").contains(event.target)) closeModelPicker(); if (!$("#command-picker").classList.contains("hidden") && !$("#command-picker").contains(event.target) && !$("#slash-button").contains(event.target) && event.target !== $("#prompt")) closeCommandPicker() });
  $("#chat-search").oninput = () => { clearTimeout(state.searchTimer); state.searchTimer = setTimeout(refreshConversations, 180) }; $("#archive-view").onclick = () => { state.showArchived = !state.showArchived; refreshConversations() }; $("#mobile-menu").onclick = () => $("#sidebar").classList.toggle("open"); $("#sidebar-toggle").onclick = () => { if (innerWidth < 801) $("#sidebar").classList.toggle("open") };
  $$('.suggestions button').forEach(button => button.onclick = () => { state.followOutput = true; sendPrompt(button.dataset.prompt) });
  const composer = $("#composer-form"); ["dragenter", "dragover"].forEach(name => composer.addEventListener(name, event => { event.preventDefault(); composer.classList.add("dragging") })); ["dragleave", "drop"].forEach(name => composer.addEventListener(name, event => { event.preventDefault(); composer.classList.remove("dragging") })); composer.addEventListener("drop", event => addAttachments(event.dataTransfer.files));
  document.addEventListener("keydown", event => {
    const mod = event.ctrlKey || event.metaKey; const key = event.key.toLowerCase();
    if (event.key === "Escape" && event.shiftKey) { event.preventDefault(); closeOverlays(); $("#prompt").focus(); return }
    if (event.key === "Escape") { ["#chat-menu", "#folder-menu", "#shortcuts-modal"].forEach(id => $(id).classList.add("hidden")); if (!$("#feedback-modal").classList.contains("hidden")) closeFeedback(); else if (!$("#controls-panel").classList.contains("hidden")) closeControls(); return }
    if (!mod) return;
    if (key === "k" && !event.shiftKey) { event.preventDefault(); $("#chat-search").focus(); $("#chat-search").select(); return }
    if (key === "/") { event.preventDefault(); $("#shortcuts-modal").classList.toggle("hidden"); return }
    if (!event.shiftKey) return;
    const actions = { o: () => $("#new-chat").click(), s: () => innerWidth < 801 ? $("#sidebar").classList.toggle("open") : $(".shell").classList.toggle("sidebar-collapsed"), c: copyLastResponse, ";": copyLastCodeBlock, ":": copyLastCodeBlock, r: retryLast, e: () => $("#controls-panel").classList.contains("hidden") ? openControls() : closeControls(), backspace: deleteConversation };
    if (actions[key]) { event.preventDefault(); actions[key]() }
  });
  // Folders, tags, menus, import/clone
  $("#new-folder").onclick = createFolderEntry;
  $("#import-chat").onclick = () => $("#import-input").click(); $("#import-input").onchange = event => { importConversation(event.target.files[0]); event.target.value = "" };
  $$('[data-export]').forEach(button => button.onclick = () => exportConversation(button.dataset.export)); $("#clone-chat").onclick = cloneConversation;
  $$('[data-folder-action]').forEach(button => button.onclick = () => runFolderAction(button.dataset.folderAction));
  document.addEventListener("click", event => { if (!event.target.closest("#task-menu-button")) $("#chat-menu").classList.add("hidden"); if (!event.target.closest("#folder-menu, [data-folder-menu]")) $("#folder-menu").classList.add("hidden") });
  const list = $("#conversation-list");
  list.addEventListener("dragstart", event => { const row = event.target.closest("[data-drag-id]"); if (!row) return; event.dataTransfer.setData("application/x-stemcode-task", row.dataset.dragId); event.dataTransfer.effectAllowed = "move"; row.classList.add("dragging") });
  list.addEventListener("dragend", () => $$(".dragging, .drop-target").forEach(item => item.classList.remove("dragging", "drop-target")));
  list.addEventListener("dragover", event => { const target = event.target.closest("[data-drop-folder]"); if (!target || !event.dataTransfer.types.includes("application/x-stemcode-task")) return; event.preventDefault(); $$(".drop-target").forEach(item => item !== target && item.classList.remove("drop-target")); target.classList.add("drop-target") });
  list.addEventListener("drop", event => { const target = event.target.closest("[data-drop-folder]"); const id = event.dataTransfer.getData("application/x-stemcode-task"); $$(".drop-target").forEach(item => item.classList.remove("drop-target")); if (!target || !id) return; event.preventDefault(); moveToFolder(id, target.dataset.dropFolder) });
  // Chat controls
  $("#controls-chat").onclick = () => $("#controls-panel").classList.contains("hidden") ? openControls() : closeControls(); $("#controls-close").onclick = closeControls; $("#controls-form").onsubmit = saveControls;
  $("#tag-input").onkeydown = event => { if (event.key === "Enter" || event.key === ",") { event.preventDefault(); addControlsTag(event.target.value) } else if (event.key === "Backspace" && !event.target.value && state.controlsTags.length) { state.controlsTags.pop(); renderTagChips() } };
  // Feedback & shortcuts
  $("#feedback-form").onsubmit = submitFeedback; $("#feedback-close").onclick = $("#feedback-skip").onclick = closeFeedback;
  $("#open-shortcuts").onclick = () => $("#shortcuts-modal").classList.remove("hidden"); $("#shortcuts-close").onclick = () => $("#shortcuts-modal").classList.add("hidden");
  // Prompt library & interface prefs
  $("#prompt-form").onsubmit = savePromptEntry; $("#prompt-cancel-edit").onclick = resetPromptEditor;
  $("#pref-send-key").onchange = event => savePref("sendKey", event.target.value); $("#pref-width").onchange = event => savePref("width", event.target.value); $("#pref-font").onchange = event => savePref("font", event.target.value); $("#pref-voice").onchange = event => savePref("voice", event.target.value);
  $("#pref-notify").onchange = event => savePref("notify", event.target.checked); $("#pref-wrap").onchange = event => savePref("wrap", event.target.checked); $("#pref-usage").onchange = event => savePref("usage", event.target.checked);
  if ("speechSynthesis" in window) speechSynthesis.onvoiceschanged = populateVoices;
  setupVoiceInput();
}
wire(); boot();
