/* ================================================================
   LLM Assistant - tool-picker.js
   In-chat "/" tool picker (Claude-style).

   Type "/" (at the start or after a space) to autocomplete the active
   assistant's enabled tools. Two ways to invoke:
     - Ctrl+Enter / mouse-click a tool  -> Option A: run it directly via a
       schema-driven form (deterministic — no model involved).
     - Plain Enter on "/toolId your request" (type-through) -> Option B: the
       message is sent and the backend nudges the model to call that tool.

   Loaded after chat.js; wired from llmaSetupInput().
   ================================================================ */

'use strict';

const LLMAToolPicker = {
    open: false,
    items: [],
    active: 0,
    tokenStart: -1,
    el: null,
};

// Server-resolved effective tools ∩ globally-enabled; empty when tool calling is off for the chat.
function llmaPickerTools() {
    if (!llmaEffectiveToolsEnabled()) return [];
    const asst = (LLMAState.assistants || []).find(a => a.id === llmaChatAssistantId());
    const enabledIds = asst?._effectiveToolIds || asst?.enabledToolIds || [];
    return (LLMAState.tools || []).filter(t => enabledIds.includes(t.id) && t.enabled !== false);
}

/** The server classifies the registered handler; the fallback supports a page loaded from an older server. */
function llmaToolNeedsWorkspaceScope(tool) {
    return tool?.workspaceScopeRequired === true || (tool?.workspaceScopeRequired == null && tool?.handlerId?.startsWith('code_') && tool.handlerId != 'code_todo');
}

// Everything the "/" picker lists: the user's own commands and skills first (there are few, and they would sit below a dozen tools), then the assistant's tools.
// Commands and skills do not depend on tool calling being on: a command is only text put into the message.
// Each item is { kind: 'tool' | 'command' | 'skill', id, name, description, tool? }.
function llmaPickerItems() {
    const tools = llmaPickerTools().map(t => ({ kind: 'tool', id: t.id, name: t.name, description: t.description, tool: t }));
    return llmaPromptAssets.pickerItems().concat(tools);
}

// Called when the commands and skills were (re)loaded, so an open picker shows them.
function llmaPickerOnListChanged() {
    const input = document.getElementById('llma-input');
    if (LLMAToolPicker.open && input && LLMAToolPicker.tokenStart >= 0) {
        llmaPickerOnInput(input);
    }
}

// -- Per-chat "Tools" master toggle (composer button, next to the "/" picker) --------------------

// Effective state for the ACTIVE thread: an explicit per-thread override wins; otherwise falls back
// to the active assistant's resolved master switch (missing/undefined = on, matching the server default).
function llmaEffectiveToolsEnabled() {
    if (typeof LLMAState.activeThreadToolsEnabled === 'boolean') return LLMAState.activeThreadToolsEnabled;
    const asst = (LLMAState.assistants || []).find(a => a.id === llmaChatAssistantId());
    if (typeof asst?._effectiveToolsEnabled === 'boolean') return asst._effectiveToolsEnabled;
    return asst?.toolsEnabled !== false;
}

/** Identify the configured first hop without exposing addresses or assuming an API runs inference locally. */
function llmaUpdateModelDestination() {
    let label = document.getElementById('llma-model-destination');
    if (!label) {
        return;
    }
    let ids = [LLMAState.currentModel];
    if (LLMAState.compareMode && LLMAState.compareModelB) {
        ids.push(LLMAState.compareModelB);
    }
    let names = ids.map(id => {
        let routes = new Set((LLMAState.availableModels || []).filter(m => m.id == id).map(m =>
            m.provider == 'hartsy-local' ? translate('Local model')
                : m.metadata?.endpoint == 'loopback' ? translate('Local API')
                : m.metadata?.endpoint == 'network' ? translate('Network API') : translate('Route unknown')));
        return routes.size == 1 ? [...routes][0] : translate('Route unknown');
    });
    label.textContent = ids[0] ? [...new Set(names)].join(' + ') : '';
    label.title = translate('Where SwarmUI sends chat requests. An API can forward requests elsewhere. Tool access is separate.');
}

/** Describe configured tools only. A model provider or other integration can independently be remote. */
function llmaToolAccess(assistant, enabled, code = false) {
    let ids = assistant?._effectiveToolIds || assistant?.enabledToolIds || [];
    let tools = (LLMAState.tools || []).filter(t => ids.includes(t.id) && t.enabled !== false);
    let names = tools.filter(t => t.externalAccess).map(t => t.name || t.id);
    if (code) {
        names.push(translate('Code tools'));
    }
    let unknown = !assistant || LLMAState.loadErrors?.tools || tools.some(t => t.externalAccess == null);
    let label = !enabled ? translate('Tools off') : names.length ? translate('External tools')
        : unknown ? translate('Tool access unknown') : translate('No external tools listed');
    let note = translate('This describes tools only. The selected model provider and other integrations may still send data elsewhere.');
    let detail = enabled && names.length ? translate('These tools may send data outside SwarmUI') + ' — ' + names.join(', ') + '. ' : '';
    return { label, title: detail + note, external: enabled && names.length > 0 };
}

/** Keep the tool access notice in sync with the selected chat, including per-chat overrides. */
function llmaUpdateToolAccess() {
    let button = document.getElementById('llma-tool-access');
    if (!button) {
        return;
    }
    let assistant = (LLMAState.assistants || []).find(a => a.id == llmaChatAssistantId());
    let code = typeof llmaCodeMode != 'undefined' && llmaCodeMode.isCode && LLMAState.activeThreadToolsEnabled !== false;
    let access = llmaToolAccess(assistant, code || llmaEffectiveToolsEnabled(), code);
    button.textContent = (access.external ? '↗ ' : '') + access.label;
    button.classList.toggle('llma-external-tools', access.external);
    button.title = access.title;
    button.onclick = () => llmaShowToast(access.title, 'info');
}

// Reflects the current effective state onto the composer button (icon slash + title + aria-pressed).
function llmaUpdateToolsToggleBtn() {
    llmaUpdateToolAccess();
    const btn = document.getElementById('llma-tools-toggle-btn');
    if (!btn) return;
    const enabled = llmaEffectiveToolsEnabled();
    btn.classList.toggle('off', !enabled);
    btn.setAttribute('aria-pressed', String(enabled));
    // title is reassigned every time this runs — translate() directly, never class="translate".
    btn.title = enabled
        ? translate('Tool calling is ON for this chat — click to turn off')
        : translate('Tool calling is OFF for this chat — no tool prompt is sent. Click to turn on.');
}

// Flips the per-thread override and persists it server-side. A brand-new (not-yet-created) thread has
// no id yet — in that case just flip the assistant-inherited default locally; llmaCreateThread will
// carry it over as the thread's initial override once the first message actually creates the thread.
async function llmaToggleThreadTools() {
    const next = !llmaEffectiveToolsEnabled();
    if (!LLMAState.activeThreadId) {
        LLMAState.activeThreadToolsEnabled = next;
        llmaUpdateToolsToggleBtn();
        if (typeof llmaUpdateToolApprovalAvailability === 'function') llmaUpdateToolApprovalAvailability();
        llmaPickerClose();
        return;
    }
    try {
        const result = await llmaRequest('LLMAssistantSetThreadToolsEnabled', { threadId: LLMAState.activeThreadId, enabled: next });
        if (!result?.success) {
            llmaShowToast(result?.error || 'Failed to update the tools setting.', 'error');
            return;
        }
        LLMAState.activeThreadToolsEnabled = next;
        llmaUpdateToolsToggleBtn();
        if (typeof llmaUpdateToolApprovalAvailability === 'function') llmaUpdateToolApprovalAvailability();
        llmaPickerClose();
        llmaShowToast(next ? 'Tool calling enabled for this chat.' : 'Tool calling disabled for this chat — no tool prompt will be sent.', 'info');
    } catch (e) {
        llmaShowToast(llmaShortError(e) || 'Failed to update the tools setting.', 'error');
    }
}

// A "/word" token immediately before the cursor (slash at start or after whitespace — so URLs/paths
// like http://x don't trigger it). Returns { query, start, end } or null.
function llmaPickerToken(input) {
    const pos = input.selectionStart ?? input.value.length;
    const before = input.value.slice(0, pos);
    let reference = before.match(/(?:^|\s)@([^\s@"']*)$/);
    if (reference) {
        return { reference: true, query: reference[1].toLowerCase(), start: pos - reference[1].length - 1, end: pos };
    }
    const m = before.match(/(?:^|\s)\/([\w-]*)$/);
    if (!m) return null;
    return { query: m[1].toLowerCase(), start: pos - m[1].length - 1, end: pos };
}

// Leading "/toolId rest..." used by Option B on send. Returns { toolId, message } or null
// (only when toolId is a real enabled tool).
function llmaPickerExtractForceTool(message) {
    const m = (message || '').match(/^\/([\w-]+)\b\s*([\s\S]*)$/);
    if (!m) return null;
    if (!llmaPickerTools().some(t => t.id === m[1])) return null;
    return { toolId: m[1], message: m[2].trim() };
}

function llmaPickerEnsureEl() {
    if (LLMAToolPicker.el && LLMAToolPicker.el.isConnected) return LLMAToolPicker.el;
    const wrap = document.querySelector('.llma-input-wrap');
    if (!wrap) return null;
    const el = document.createElement('div');
    el.className = 'llma-tool-popup';
    el.id = 'llma-tool-popup';
    el.style.display = 'none';
    el.setAttribute('role', 'listbox');
    // A list that scrolls must be reachable by keyboard; the composer keeps focus and moves the selection.
    el.tabIndex = 0;
    el.setAttribute('aria-label', translate('Tools'));
    wrap.appendChild(el);
    LLMAToolPicker.el = el;
    return el;
}

function llmaPickerClose() {
    LLMAToolPicker.open = false;
    if (LLMAToolPicker.el) LLMAToolPicker.el.style.display = 'none';
    document.getElementById('llma-tools-btn')?.classList.remove('active');
    if (LLMAToolPicker._awayHandler) {
        document.removeEventListener('mousedown', LLMAToolPicker._awayHandler, true);
        LLMAToolPicker._awayHandler = null;
    }
    const input = document.getElementById('llma-input');
    if (input) { input.removeAttribute('aria-activedescendant'); input.removeAttribute('aria-controls'); }
}

// Open the picker as a full menu of the assistant's tools, triggered by the "/" button instead of
// by typing. tokenStart = -1 so selecting a tool won't try to strip a typed "/token" from the input.
// Clicking the button again (or anywhere outside) closes it.
function llmaPickerOpenAll() {
    const input = document.getElementById('llma-input');
    if (LLMAToolPicker.open && LLMAToolPicker.tokenStart === -1) { llmaPickerClose(); return; }
    const items = llmaPickerItems();
    if (items.length === 0) {
        if (typeof llmaShowToast === 'function') {
            llmaShowToast(llmaEffectiveToolsEnabled()
                ? 'No tools are enabled for this assistant.'
                : 'Tool calling is off for this chat — click the tools toggle to turn it back on.', 'info');
        }
        input?.focus();
        return;
    }
    LLMAToolPicker.items = items;
    LLMAToolPicker.tokenStart = -1;
    LLMAToolPicker.active = 0;
    LLMAToolPicker.open = true;
    llmaPickerRender();
    document.getElementById('llma-tools-btn')?.classList.add('active');
    input?.focus();
    // One-shot outside-click closer (capture phase so it runs before the popup item's mousedown,
    // which lives inside the popup and is therefore exempt). Deferred so this opening click doesn't trip it.
    setTimeout(() => {
        const onAway = (e) => {
            const pop = LLMAToolPicker.el;
            const btn = document.getElementById('llma-tools-btn');
            if (pop?.contains(e.target) || btn?.contains(e.target)) return;
            llmaPickerClose();
        };
        document.addEventListener('mousedown', onAway, true);
        LLMAToolPicker._awayHandler = onAway;
    }, 0);
}

// Recompute on each input change.
function llmaReferenceItems() {
    let items = [];
    if (llmaCodeMode.isCode) {
        let sources = new Map(llmaCodeMode.listings);
        if (llmaCodeMode.searchResults) {
            sources.set('', llmaCodeMode.searchResults);
        }
        for (let [folder, listing] of sources) {
            for (let entry of listing.entries) {
                if (entry.type != 'dir') {
                    let path = folder ? folder + '/' + entry.name : entry.name;
                    items.push({ kind: 'file', id: path, description: translate('Insert a workspace path') });
                }
            }
        }
    }
    for (let thread of LLMAState.threads || []) {
        if (thread.parentThreadId == LLMAState.activeThreadId && thread.sessionStatus != 'archived' && llmaSessions.isSession(thread)) {
            items.push({ kind: 'agent', id: thread.id, name: thread.title, description: thread.title });
        }
    }
    return items;
}

/** Filter slash commands or reference suggestions at the caret. */
function llmaPickerOnInput(input) {
    const tok = llmaPickerToken(input);
    if (!tok) { llmaPickerClose(); return; }
    let all = tok.reference ? llmaReferenceItems() : llmaPickerItems();
    const items = tok.query
        ? all.filter(t => `${t.id} ${t.name || ''}`.toLowerCase().includes(tok.query))
        : all;
    // Keep the popup open with an explanatory empty state — silently closing looked broken.
    // Reassigned on every keystroke — translate() directly (never class="translate").
    // The "No tools match" case appends the user's own typed search text, which is never translated.
    LLMAToolPicker.emptyMessage = items.length === 0
        ? (all.length === 0
            ? (llmaEffectiveToolsEnabled() ? translate('No tools are enabled for this assistant.') : translate('Tool calling is off for this chat.'))
            : `${translate('No tools match')} "/${tok.query}".`)
        : null;
    if (tok.reference && !items.length) {
        LLMAToolPicker.emptyMessage = translate('No matching files or agents. Expand a folder in Files to include it.');
    }
    LLMAToolPicker.items = tok.reference ? items.slice(0, 30) : items;
    LLMAToolPicker.tokenStart = tok.start;
    LLMAToolPicker.active = 0;
    LLMAToolPicker.open = true;
    llmaPickerRender();
}

function llmaPickerRender() {
    const el = llmaPickerEnsureEl();
    if (!el) return;
    if (LLMAToolPicker.items.length === 0) {
        el.innerHTML = `<div class="llma-tool-popup-empty">${llmaEscapeHtml(LLMAToolPicker.emptyMessage || translate('No tools available.'))}</div>`;
        el.style.display = '';
        return;
    }
    el.innerHTML =
        LLMAToolPicker.items.map((t, i) => `
            <div class="llma-tool-popup-item${i === LLMAToolPicker.active ? ' active' : ''}" id="llma-tool-opt-${i}" data-idx="${i}" role="option" aria-selected="${i === LLMAToolPicker.active}">
                <div class="llma-tool-popup-name">${['file', 'agent'].includes(t.kind) ? '@' : '/'}${llmaEscapeHtml(t.id)}${t.kind == 'tool' ? '' : ` <span class="badge text-bg-secondary">${translate({ file: 'File', agent: 'Agent', skill: 'Skill', command: 'Command' }[t.kind])}</span>`}</div>
                <div class="llma-tool-popup-desc">${llmaEscapeHtml(t.description || t.name || '')}</div>
            </div>`).join('') +
        `<div class="llma-tool-popup-foot">${['file', 'agent'].includes(LLMAToolPicker.items[0]?.kind) ? translate('Enter or click to insert a reference. No file contents are attached.') : translate('↑↓ / Tab navigate · Ctrl+Enter or click to run a tool or add a command · Enter to send')}</div>`;
    el.style.display = '';
    const input = document.getElementById('llma-input');
    if (input) {
        input.setAttribute('aria-controls', 'llma-tool-popup');
        input.setAttribute('aria-activedescendant', `llma-tool-opt-${LLMAToolPicker.active}`);
    }
    el.querySelectorAll('.llma-tool-popup-item').forEach(node => {
        // mousedown (not click) so it fires before the input loses focus.
        node.addEventListener('mousedown', (e) => {
            e.preventDefault();
            llmaPickerSelect(LLMAToolPicker.items[parseInt(node.dataset.idx, 10)]);
        });
    });
    const active = el.querySelector('.llma-tool-popup-item.active');
    if (active) active.scrollIntoView({ block: 'nearest' });
}

function llmaPickerMove(delta) {
    const n = LLMAToolPicker.items.length;
    if (n === 0) return;
    LLMAToolPicker.active = (LLMAToolPicker.active + delta + n) % n;
    llmaPickerRender();
}

// Returns true if the keydown was consumed by the popup (caller should not also act on it).
function llmaPickerOnKeydown(e) {
    if (!LLMAToolPicker.open) return false;
    if (e.key === 'ArrowDown' || (e.key === 'Tab' && !e.shiftKey)) { e.preventDefault(); llmaPickerMove(1); return true; }
    if (e.key === 'ArrowUp'   || (e.key === 'Tab' && e.shiftKey))  { e.preventDefault(); llmaPickerMove(-1); return true; }
    if (e.key == 'Enter' && !e.shiftKey && ['agent', 'file'].includes(LLMAToolPicker.items[LLMAToolPicker.active]?.kind)) {
        e.preventDefault();
        llmaPickerSelect(LLMAToolPicker.items[LLMAToolPicker.active]);
        return true;
    }
    if (e.key === 'Enter' && (e.ctrlKey || e.metaKey)) {
        e.preventDefault();
        const t = LLMAToolPicker.items[LLMAToolPicker.active];
        if (t) llmaPickerSelect(t);
        return true;
    }
    if (e.key === 'Escape') { e.preventDefault(); llmaPickerClose(); return true; }
    // Plain Enter and ordinary typing fall through — Enter sends (Option B).
    return false;
}

// Option A: strip the "/token" from the input and open the args form. A command or skill is not run from here: its "/name " goes into the input,
// ready for the arguments, and sending expands it (see llmaPromptAssets).
function llmaPickerSelect(item) {
    if (!item) return;
    const input = document.getElementById('llma-input');
    if (item.kind != 'tool') {
        if (input) {
            let text = ['file', 'agent'].includes(item.kind) ? '@' + JSON.stringify(item.id) + ' ' : `/${item.id} `;
            if (LLMAToolPicker.tokenStart >= 0) {
                const pos = input.selectionStart ?? input.value.length;
                input.value = input.value.slice(0, LLMAToolPicker.tokenStart) + text + input.value.slice(pos);
                input.selectionStart = input.selectionEnd = LLMAToolPicker.tokenStart + text.length;
            }
            else {
                input.value = text + input.value;
                input.selectionStart = input.selectionEnd = text.length;
            }
            input.dispatchEvent(new Event('input'));
            input.focus();
        }
        llmaPickerClose();
        return;
    }
    if (input && LLMAToolPicker.tokenStart >= 0) {
        const pos = input.selectionStart ?? input.value.length;
        input.value = input.value.slice(0, LLMAToolPicker.tokenStart) + input.value.slice(pos);
        input.dispatchEvent(new Event('input'));
    }
    llmaPickerClose();
    llmaToolFormOpen(item.tool);
}

// ── Option A: schema-driven args form, inline above the input ──────────────────────────────────
function llmaToolFormOpen(tool) {
    llmaToolFormClose();
    const area = document.querySelector('.llma-input-area');
    if (!area) return;
    const schema = tool.parameters || {};
    const props = schema.properties || {};
    const required = schema.required || [];
    let fields = '';
    for (const [key, def] of Object.entries(props)) {
        fields += llmaToolFormField(key, def || {}, required.includes(key));
    }
    if (!fields) fields = `<div class="llma-tool-form-empty">${translate('This tool takes no parameters.')}</div>`;

    const form = document.createElement('div');
    form.className = 'llma-tool-form';
    form.id = 'llma-tool-form';
    // "Run" is static chrome; the tool id after it is user/tool data and is never translated.
    form.innerHTML = `
        <div class="llma-tool-form-head">
            <span class="llma-tool-form-title">${translate('Run')} <code>/${llmaEscapeHtml(tool.id)}</code></span>
            <button type="button" class="llma-icon-btn llma-tool-form-close" aria-label="${translate('Cancel')}">&times;</button>
        </div>
        <div class="llma-tool-form-body">${fields}</div>
        <div class="llma-tool-form-actions">
            <button type="button" class="basic-button llma-tool-form-run">${translate('Run tool')}</button>
            <button type="button" class="llma-tool-form-cancel">${translate('Cancel')}</button>
        </div>`;
    area.insertBefore(form, area.firstChild);
    form.querySelector('.llma-tool-form-close')?.addEventListener('click', llmaToolFormClose);
    form.querySelector('.llma-tool-form-cancel')?.addEventListener('click', llmaToolFormClose);
    form.querySelector('.llma-tool-form-run')?.addEventListener('click', () => llmaToolFormRun(tool, form));
    form.addEventListener('keydown', (e) => {
        if (e.key === 'Escape') { e.preventDefault(); llmaToolFormClose(); }
        else if (e.key === 'Enter' && (e.ctrlKey || e.metaKey)) { e.preventDefault(); llmaToolFormRun(tool, form); }
    });
    const first = form.querySelector('input, textarea, select');
    if (first) setTimeout(() => first.focus(), 30);
}

function llmaToolFormField(key, def, req) {
    const type = def.type || 'string';
    const id = `llma-tf-${key}`.replace(/[^\w-]/g, '_');
    const safeKey = llmaEscapeHtml(key);
    const ph = llmaEscapeHtml(def.description || '');
    const label = `<label for="${id}">${safeKey}${req ? ' <span class="llma-tool-req">*</span>' : ''}</label>`;
    let control;
    if (Array.isArray(def.enum)) {
        control = `<select id="${id}" data-key="${safeKey}" data-type="string">${def.enum.map(v => `<option value="${llmaEscapeHtml(String(v))}">${llmaEscapeHtml(String(v))}</option>`).join('')}</select>`;
    } else if (type === 'boolean') {
        control = `<input type="checkbox" id="${id}" data-key="${safeKey}" data-type="boolean">`;
    } else if (type === 'number' || type === 'integer') {
        control = `<input type="number" id="${id}" data-key="${safeKey}" data-type="number" placeholder="${ph}">`;
    } else if (['content', 'text', 'body', 'prompt', 'negativeprompt'].includes(key)) {
        // Multi-line only for body-like keys — a verbose description doesn't make `path` a textarea.
        control = `<textarea id="${id}" data-key="${safeKey}" data-type="string" rows="4" placeholder="${ph}"></textarea>`;
    } else {
        control = `<input type="text" id="${id}" data-key="${safeKey}" data-type="string" placeholder="${ph}">`;
    }
    return `<div class="llma-tool-form-field">${label}${control}</div>`;
}

function llmaToolFormClose() {
    document.getElementById('llma-tool-form')?.remove();
}

async function llmaToolFormRun(tool, form) {
    if (llmaLeafCoordinator.refuse(LLMAState.activeThreadId)) return;
    const args = {};
    let missing = null;
    const required = tool.parameters?.required || [];
    form.querySelectorAll('[data-key]').forEach(ctrl => {
        const key = ctrl.dataset.key;
        const t = ctrl.dataset.type;
        let val;
        if (t === 'boolean') { val = ctrl.checked; }
        else if (t === 'number') { val = ctrl.value === '' ? undefined : Number(ctrl.value); }
        else { val = ctrl.value; }
        if (required.includes(key) && (val === undefined || val === '')) { missing = missing || key; }
        if (val !== undefined && val !== '' && val !== false) { args[key] = val; }
        else if (t === 'boolean' && val === true) { args[key] = true; }
    });
    if (missing) { llmaShowToast(`Please fill in the required field "${missing}".`, 'error'); return; }
    llmaToolFormClose();
    await llmaRunToolDirect(tool, args);
}

// Executes the tool directly and renders it in the chat as a tool_call + tool_result pair — visually
// identical to a model-initiated call. The backend persists it into the thread (when threadId is set).
async function llmaRunToolDirect(tool, args) {
    if (llmaCodeMode.workspaceBlocked) {
        llmaShowToast(llmaCodeMode.workspaceBlockMessage(), 'info');
        return;
    }
    let release = llmaLeafCoordinator.acquire(LLMAState.activeThreadId);
    if (!release) return;
    try {
    if (!LLMAState.activeThreadId) {
        let created = await llmaCreateThread(LLMAState.activeAssistantId);
        if (!created || created.navigated) return;
        release();
        release = llmaLeafCoordinator.acquire(LLMAState.activeThreadId);
        if (!release) return;
    }
    const threadId = LLMAState.activeThreadId;
    // No chat could be made (it said why): the call would have nowhere to be saved.
    if (!threadId) return;
    if (!await llmaCodeMode.ensurePendingWorkspace() || threadId != LLMAState.activeThreadId) return;
    if (llmaToolNeedsWorkspaceScope(tool)
        && (!await llmaCodeMode.ensureChatCodeScope(threadId, tool.id) || threadId != LLMAState.activeThreadId)) return;
    llmaShowChatPanel();
    llmaOnboarding.onSend();
    const assistantId = llmaChatAssistantId();
    const callId = llmaGenerateId();
    const msgId = llmaGenerateId();
    llmaAppendMessageToDOM('assistant', '', null, msgId);
    const bubble = document.querySelector(`[data-msg-id="${msgId}"] .llma-msg-bubble`);
    bubble?.querySelector('.llma-typing')?.remove();
    if (bubble) llmaRenderToolCall(bubble, { id: callId, name: tool.id, arguments: args });
    llmaScrollToBottom();

    let result;
    // Whether the server answered with a call it ran, which it then saved on the chat.
    let ran = false;
    try {
        const res = await llmaRequest('LLMAssistantExecuteTool', {
            toolId: tool.id,
            arguments: args,
            callId,
            assistantId,
            threadId,
            ...(threadId && (llmaCodeMode.isCode || llmaToolNeedsWorkspaceScope(tool)) ? { expectedWorkspace: llmaCodeMode.workspaceId || 'user:default', expectedScope: llmaCodeMode.scopeToken } : {}),
            messageId: msgId,
        });
        ran = res?.success !== false;
        result = res?.result ?? { success: ran };
    } catch (e) {
        result = { success: false, error: llmaShortError(e) || 'Tool execution failed' };
    }
    if (bubble) llmaRenderToolResult(bubble, { id: callId, name: tool.id, result });
    llmaScrollToBottom();

    // Another chat may be on screen by now: this one is read when it is opened.
    if (LLMAState.activeThreadId !== threadId) return;
    // Mirror into in-memory history + assets (the backend already persisted the thread copy, under this id).
    const node = {
        id: msgId, role: 'assistant', content: '', timestamp: new Date().toISOString(),
        toolCalls: [{ id: callId, name: tool.id, arguments: args, result }],
        parentId: LLMAState.activeLeafId ?? null,
    };
    LLMAState.messages.push(node);
    (LLMAState.allNodes = LLMAState.allNodes || []).push(node);
    // A reply that started meanwhile is the tip.
    if (!LLMAState.isGenerating) LLMAState.activeLeafId = msgId;
    if (!ran) llmaActions.markUnsaved(node);
    if (typeof llmaRebuildAssetsForThread === 'function') llmaRebuildAssetsForThread();
    // The chat as saved decides where the call hangs.
    await llmaSaveActiveThread();
    } finally { release?.(); }
}
