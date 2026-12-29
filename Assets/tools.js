/* ================================================================
   LLM Assistant - tools.js
   Tool management UI: list, edit, save, delete, test tools.
   ================================================================ */

'use strict';

// -- State --
let llmaEditingToolId = null;
LLMAState.tools = LLMAState.tools || [];
// Writes to one tool must arrive in the order the switches were changed. Loads wait for all writes.
let llmaToolToggleWrites = new Map();
let llmaToolToggleVersion = 0;

// IDs of built-in tools whose editor shows a per-user "Tool Config" block.
// Add new IDs here when wiring config support for additional tools.
const LLMA_TOOLS_WITH_CONFIG = new Set(['generate_image', 'file_write']);

// Built-in tools that are rate-limited server-side (ToolRateLimitService.DefaultLimits) — these get a
// generic "Rate limit" field in the editor regardless of whether they also have tool-specific config.
// Values here are for display only (the placeholder); the server's defaults are the source of truth.
const LLMA_TOOL_DEFAULT_RATE_LIMITS = {
    http_request: 60,
    web_search: 30,
    shell_exec: 20,
    generate_image: 100,
    batch_caption_folder: 5,
};

// -- Load Tools --
async function llmaLoadTools() {
    while (true) {
        await Promise.allSettled([...llmaToolToggleWrites.values()]);
        let version = llmaToolToggleVersion;
        let result, error;
        try {
            result = await llmaRequest('LLMAssistantGetTools', {});
            if (result?.success === false) throw new Error(result.error || 'Failed to load tools');
        }
        catch (e) {
            error = e;
        }
        // A toggle made during this read makes its response stale, even if the write has since completed.
        if (version !== llmaToolToggleVersion || llmaToolToggleWrites.size) continue;
        LLMAState.tools = Array.isArray(result?.tools) ? result.tools : [];
        if (typeof result?.canWriteShared === 'boolean') LLMAState.canWriteShared = result.canWriteShared;
        LLMAState.loadErrors.tools = error ? llmaShortError(error) || 'Failed to load tools' : null;
        llmaUpdateToolAccess();
        if (document.querySelector('#llma-assistant-grid .llma-asst-card')) {
            llmaRenderWelcomeAssistants();
        }
        llmaRenderToolList();
        return;
    }
}

/** Save a snapshot after earlier changes to the same tool, then reload the authoritative list. */
function llmaQueueToolToggle(tool) {
    let id = tool.id;
    let scope = tool._scope === 'shared' ? 'shared' : 'personal';
    let payload = JSON.stringify(tool);
    let previous = llmaToolToggleWrites.get(id) || Promise.resolve();
    llmaToolToggleVersion++;
    let write = previous.then(async () => {
        try {
            let result = await llmaRequest('LLMAssistantSaveTool', { tool: payload, scope });
            if (!result || result.success === false) throw new Error(result?.error || 'Failed to save tool');
        }
        catch (error) {
            llmaShowToast(`${translate('Could not save tool')}: ${llmaShortError(error) || translate('Unknown error')}`, 'error');
        }
    });
    llmaToolToggleWrites.set(id, write);
    write.then(() => {
        if (llmaToolToggleWrites.get(id) === write) llmaToolToggleWrites.delete(id);
        if (!llmaToolToggleWrites.size) llmaLoadTools();
    });
}

/** Filter only the rendered rows. The chat and assistant editor need the complete catalog. */
function llmaFilterToolList() {
    let search = document.getElementById('llma-tool-search').value.trim().toLowerCase();
    let status = document.getElementById('llma-tool-status').value;
    let shown = 0;
    for (let row of document.querySelectorAll('#llma-tool-list .llma-tool-list-item')) {
        let matches = (row.dataset.toolId + ' ' + row.querySelector('.llma-tool-list-name').textContent).toLowerCase().includes(search);
        let state = row.classList.contains('disabled') ? 'disabled' : 'enabled';
        row.hidden = !matches || !!status && state != status;
        if (!row.hidden) shown++;
    }
    document.getElementById('llma-tool-results').textContent = !LLMAState.tools.length ? ''
        : shown ? `${shown} / ${LLMAState.tools.length} ${translate('tools')}` : translate('No matching tools. Clear the search or change the filter.');
}

// -- Render Tool List (Settings Tab) --
function llmaRenderToolList() {
    const container = document.getElementById('llma-tool-list');
    if (!container) return;

    if (!LLMAState.tools.length) {
        container.innerHTML = `<div class="llma-empty-state">${translate(LLMAState.loadErrors.tools ? 'Could not load tools. Reopen this section to retry.' : 'No tools available.')}</div>`;
        llmaFilterToolList();
        return;
    }

    let html = '';
    for (const tool of LLMAState.tools) {
        const disabled = tool.enabled === false;
        let name = llmaEscapeHtml(tool.name || tool.id);
        let access = tool.externalAccess ? translate('External access') : tool.externalAccess == null ? translate('Access unknown') : translate('No external access listed');
        // A tool from an MCP server is managed on the MCP Servers tab: it says which server it is from and offers no edit or delete here.
        const sourceBadge = tool.isDynamic ? ` <span class="llma-scope-badge llma-scope-shared" title="${translate('From an MCP server. Manage it on the MCP Servers tab.')}">${llmaEscapeHtml(tool.serverName || tool.source)}</span>` : '';
        const scopeBadge = tool._scope === 'shared'
            ? ` <span class="llma-scope-badge llma-scope-shared" title="${translate('Shared — visible to all users on this instance')}">${translate('shared')}</span>`
            : (tool._scope === 'personal' ? ` <span class="llma-scope-badge llma-scope-personal" title="${translate('Personal — only visible to you')}">${translate('personal')}</span>` : '');
        html += `
            <div class="llma-tool-list-item${disabled ? ' disabled' : ''}" data-tool-id="${llmaEscapeHtml(tool.id)}">
                <div class="llma-tool-list-info">
                    <div class="llma-tool-list-name">${name}${sourceBadge}${tool.isDynamic ? '' : scopeBadge}</div>
                    <div class="small">${tool.externalAccess ? '↗ ' : ''}${access}</div>
                    <details class="llma-tool-details">
                        <summary>${translate('Details')} · ${llmaEscapeHtml(tool.id)}</summary>
                        <div class="llma-tool-list-desc">${llmaEscapeHtml(tool.description || '')}</div>
                        <span class="llma-tool-badge">${tool.isBuiltIn ? translate('Built-in') : llmaEscapeHtml(tool.handlerType || tool.source || 'custom')}</span>
                        ${tool.isDynamic ? translate('Manage this tool in MCP servers.') : ''}
                    </details>
                </div>
                <div class="llma-tool-list-actions">
                    ${tool.isDynamic ? translate(disabled ? 'Off' : 'On') : `<label class="llma-tool-toggle" title="${translate(disabled ? 'Disabled' : 'Enabled')}">
                        <input type="checkbox" aria-label="${translate('Enable')} ${name}" class="llma-tool-enable" data-tool-id="${llmaEscapeHtml(tool.id)}" ${disabled ? '' : 'checked'}>
                        <span>${translate(disabled ? 'Off' : 'On')}</span>
                    </label>
                    <button class="basic-button llma-tool-edit" aria-label="${translate('Edit')} ${name}" data-tool-id="${llmaEscapeHtml(tool.id)}">${translate('Edit')}</button>`}
                    ${tool.isBuiltIn || tool.isDynamic ? '' : `<button class="basic-button llma-tool-delete" aria-label="${translate('Delete')} ${name}" data-tool-id="${llmaEscapeHtml(tool.id)}">${translate('Delete')}</button>`}
                </div>
            </div>`;
    }
    container.innerHTML = html;
    llmaFilterToolList();
    llmaUpdateToolRowLocks();

    container.querySelectorAll('.llma-tool-enable').forEach(el => {
        el.addEventListener('change', () => {
            const id = el.dataset.toolId;
            const tool = LLMAState.tools.find(t => t.id === id);
            if (!tool) return;
            tool.enabled = el.checked;
            let item = el.closest('.llma-tool-list-item');
            item?.classList.toggle('disabled', !el.checked);
            let label = el.closest('.llma-tool-toggle');
            if (label) {
                label.title = translate(el.checked ? 'Enabled' : 'Disabled');
                label.querySelector('span').textContent = translate(el.checked ? 'On' : 'Off');
            }
            llmaQueueToolToggle(tool);
            llmaFilterToolList();
        });
    });
    container.querySelectorAll('.llma-tool-edit').forEach(btn => {
        btn.addEventListener('click', () => {
            const id = btn.dataset.toolId;
            const tool = LLMAState.tools.find(t => t.id === id);
            if (tool) llmaShowToolEditor(tool);
        });
    });
    container.querySelectorAll('.llma-tool-delete').forEach(btn => {
        btn.addEventListener('click', () => llmaDeleteTool(btn.dataset.toolId));
    });
}

// -- Tool Editor --
let llmaToolSession = null;
// A tool remains busy until both writes and the definition refresh have completed.
let llmaToolEditorWrites = new Map();

/** Do not reopen, toggle or delete a tool using a pre-save copy of its definition. */
function llmaUpdateToolRowLocks() {
    for (let row of document.querySelectorAll('#llma-tool-list .llma-tool-list-item')) {
        let busy = llmaToolEditorWrites.has(row.dataset.toolId);
        for (let action of row.querySelectorAll('.llma-tool-list-actions [data-tool-id]')) {
            action.disabled = busy;
        }
    }
}

/** Ignore test arguments, which never form part of a saved tool. */
function llmaToolFieldValue(field) {
    return field.type == 'checkbox' ? field.checked : field.value;
}

function llmaToolDraftDirty() {
    if (!llmaToolEditorIsOpen() || !llmaToolSession) return false;
    for (let [field, original] of llmaToolSession.baseline) {
        if (llmaToolFieldValue(field) !== original) return true;
    }
    return false;
}

function llmaDiscardToolEditor() {
    if (llmaToolDraftDirty() && !confirm(translate('Discard unsaved changes?'))) return false;
    llmaToolSession = null;
    document.getElementById('llma-tool-editor').style.display = 'none';
    return true;
}

function llmaOpenCreateToolEditor() {
    llmaShowToolEditor(null);
}

function llmaShowToolEditor(tool) {
    const editor = document.getElementById('llma-tool-editor');
    if (!editor || !llmaDiscardToolEditor()) return;
    editor.style.display = '';
    llmaEditingToolId = tool ? tool.id : null;
    let session = llmaToolSession = { baseline: new Map(), configFields: [], saving: false };
    document.getElementById('llma-tool-save').disabled = false;

    const title = document.getElementById('llma-tool-editor-title');
    // Reassigned every time the editor opens — translate() directly, never class="translate".
    // "Edit:" is static chrome; the tool name/id after it is user data and is never translated.
    if (title) title.textContent = tool ? `${translate('Edit:')} ${tool.name || tool.id}` : translate('New Tool');

    const deleteBtn = document.getElementById('llma-tool-delete');
    if (deleteBtn) deleteBtn.style.display = (tool && !tool.isBuiltIn) ? '' : 'none';

    llmaSetEl('llma-tool-id', tool?.id || '');
    llmaSetEl('llma-tool-name', tool?.name || '');
    llmaSetEl('llma-tool-description', tool?.description || '');

    const idInput = document.getElementById('llma-tool-id');
    if (idInput) idInput.disabled = !!tool;

    const nameInput = document.getElementById('llma-tool-name');
    if (nameInput) nameInput.disabled = !!tool?.isBuiltIn;

    const handlerSel = document.getElementById('llma-tool-handler-type');
    if (handlerSel) {
        handlerSel.value = tool?.handlerType || 'builtin';
        handlerSel.disabled = !!tool?.isBuiltIn;
    }

    const handlerIdInput = document.getElementById('llma-tool-handler-id');
    if (handlerIdInput) {
        handlerIdInput.value = tool?.handlerId || '';
        handlerIdInput.disabled = !!tool?.isBuiltIn;
    }

    const schemaArea = document.getElementById('llma-tool-schema');
    if (schemaArea) {
        const params = tool?.parameters || { type: 'object', properties: {}, required: [] };
        schemaArea.value = JSON.stringify(params, null, 2);
        schemaArea.disabled = !!tool?.isBuiltIn;
    }

    llmaSetElChecked('llma-tool-enabled', tool?.enabled !== false);

    const scopeWrap = document.getElementById('llma-tool-scope-toggle');
    const scopeCheckbox = document.getElementById('llma-tool-scope-shared');
    if (scopeWrap) scopeWrap.style.display = LLMAState.canWriteShared ? '' : 'none';
    if (scopeCheckbox) {
        scopeCheckbox.checked = tool?._scope === 'shared';
        // Built-in tools always live in the shared layer; don't let admins accidentally demote them.
        scopeCheckbox.disabled = !!tool?.isBuiltIn;
    }

    const noteEl = document.getElementById('llma-tool-editor-note');
    if (noteEl) {
        noteEl.textContent = tool?.isBuiltIn
            ? translate('This is a built-in tool. Only description and enabled state can be edited.')
            : '';
        noteEl.style.display = tool?.isBuiltIn ? '' : 'none';
    }

    // Clear test UI
    const testArgs = document.getElementById('llma-tool-test-args');
    if (testArgs) testArgs.value = '{}';
    const testResult = document.getElementById('llma-tool-test-result');
    if (testResult) testResult.textContent = '';

    // Per-user tool config (eg generate_image's default preset, file_write's extra extensions).
    // Only meaningful for built-in tools that opt in via LLMA_TOOLS_WITH_CONFIG.
    llmaSetupToolConfigPanel(tool?.id, session);
    for (let field of editor.querySelectorAll('input, select, textarea')) {
        if (field.id != 'llma-tool-test-args' && !field.closest('.llma-tool-config-section')) {
            session.baseline.set(field, llmaToolFieldValue(field));
        }
    }
    title.tabIndex = -1;
    title.focus({ preventScroll: true });
    editor.scrollIntoView({ block: 'start' });
}

/** Load all configuration for this editor together. SetToolConfig replaces the whole block. */
async function llmaSetupToolConfigPanel(toolId, session) {
    let section = document.getElementById('llma-tool-config-section');
    let preset = document.getElementById('llma-config-default-preset');
    let extensions = document.getElementById('llma-config-extra-extensions');
    let limit = document.getElementById('llma-config-rate-limit');
    for (let block of section.querySelectorAll('.llma-tool-config-block')) {
        let show = block.id == 'llma-tool-config-ratelimit' ? Object.hasOwn(LLMA_TOOL_DEFAULT_RATE_LIMITS, toolId)
            : block.id == 'llma-tool-config-' + toolId;
        block.style.display = show ? '' : 'none';
        if (show) {
            let field = block.querySelector('input, select');
            field.disabled = true;
            field.value = '';
            session.configFields.push(field);
        }
    }
    section.style.display = session.configFields.length ? '' : 'none';
    if (!session.configFields.length) return;
    let needsPresets = session.configFields.includes(preset);
    if (needsPresets) preset.replaceChildren(new Option(translate('Loading…'), ''));
    if (session.configFields.includes(limit)) {
        limit.placeholder = `${translate('Default:')} ${LLMA_TOOL_DEFAULT_RATE_LIMITS[toolId]}${translate('/hour')}`;
    }
    try {
        let [reply, catalog] = await Promise.all([
            llmaRequest('LLMAssistantGetToolConfig', { toolId }),
            needsPresets ? llmaRequest('LLMAssistantGetImagePresets', {}) : null
        ]);
        if (session !== llmaToolSession || !llmaToolEditorIsOpen()) return;
        if (!reply?.success || !reply.config || (needsPresets && !Array.isArray(catalog?.presets))) {
            throw new Error('Missing tool configuration');
        }
        session.config = reply.config;
        if (needsPresets) {
            let saved = reply.config.defaultPreset || '';
            preset.replaceChildren(new Option(translate('(none)'), ''));
            for (let item of catalog.presets) {
                preset.add(new Option(item.description ? `${item.title} — ${item.description}` : item.title, item.title));
            }
            if (saved && !catalog.presets.some(p => p.title == saved)) preset.add(new Option(saved, saved));
            preset.value = saved;
        }
        if (session.configFields.includes(extensions)) extensions.value = reply.config.extraExtensions?.join(', ') || '';
        if (session.configFields.includes(limit)) limit.value = reply.config.rateLimitPerHour ?? '';
        for (let field of session.configFields) {
            session.baseline.set(field, field.value);
            field.disabled = false;
        }
    }
    catch {
        if (session !== llmaToolSession || !llmaToolEditorIsOpen()) return;
        if (needsPresets) preset.replaceChildren(new Option(translate('(unavailable)'), ''));
        llmaShowToast('Could not load tool configuration. Reopen this tool to retry.', 'error');
    }
}

/** Preserve unrelated configuration keys and capture edits before any request can switch the editor. */
function llmaToolConfigSnapshot(session, submitted) {
    let config = { ...session.config };
    let changed = false;
    for (let field of session.configFields) {
        if (!submitted.has(field) || submitted.get(field) === session.baseline.get(field)) continue;
        changed = true;
        let value = submitted.get(field).trim();
        if (field.id == 'llma-config-default-preset') {
            if (value) config.defaultPreset = value;
            else delete config.defaultPreset;
        }
        else if (field.id == 'llma-config-extra-extensions') {
            let extras = value.split(',').map(s => s.trim().replace(/^\./, '')).filter(Boolean);
            if (extras.length) config.extraExtensions = extras;
            else delete config.extraExtensions;
        }
        else if (value) config.rateLimitPerHour = Number(value);
        else delete config.rateLimitPerHour;
    }
    return changed ? config : null;
}

async function llmaSaveToolFromEditor() {
    let session = llmaToolSession;
    if (!session || session.saving) return;
    const id = document.getElementById('llma-tool-id')?.value?.trim();
    const name = document.getElementById('llma-tool-name')?.value?.trim();
    const description = document.getElementById('llma-tool-description')?.value?.trim();
    const handlerType = document.getElementById('llma-tool-handler-type')?.value?.trim() || 'builtin';
    const handlerId = document.getElementById('llma-tool-handler-id')?.value?.trim() || id;
    const enabled = document.getElementById('llma-tool-enabled')?.checked !== false;
    const schemaText = document.getElementById('llma-tool-schema')?.value?.trim() || '{}';

    if (!id) { llmaShowToast('Tool id is required', 'error'); return; }
    if (!name) { llmaShowToast('Tool name is required', 'error'); return; }

    let parameters;
    try {
        parameters = JSON.parse(schemaText);
    } catch (ex) {
        llmaShowToast('Invalid JSON in parameters schema', 'error');
        return;
    }

    const existing = LLMAState.tools.find(t => t.id === id);
    const tool = {
        ...(existing || {}),
        id,
        name,
        description,
        parameters,
        handlerType,
        handlerId,
        enabled,
    };

    const scopeCheckbox = document.getElementById('llma-tool-scope-shared');
    const wantsShared = !!(scopeCheckbox?.checked && LLMAState.canWriteShared);
    // Built-in tools stay in the shared layer regardless of UI state.
    const scope = (wantsShared || tool.isBuiltIn) ? 'shared' : 'personal';

    let submitted = new Map();
    let saveDefinition = !llmaEditingToolId;
    for (let [field, original] of session.baseline) {
        if (!field.reportValidity()) return;
        let value = llmaToolFieldValue(field);
        submitted.set(field, value);
        if (value !== original && !session.configFields.includes(field)) saveDefinition = true;
    }
    let config = llmaToolConfigSnapshot(session, submitted);
    let save = document.getElementById('llma-tool-save');
    session.saving = true;
    save.disabled = true;
    let previous = llmaToolEditorWrites.get(id);
    let release;
    let finished = new Promise(resolve => { release = resolve; });
    llmaToolEditorWrites.set(id, finished);
    llmaUpdateToolRowLocks();
    let definitionSaved = false;
    try {
        if (previous) await previous;
        if (saveDefinition) {
            let result = await llmaRequest('LLMAssistantSaveTool', { tool: JSON.stringify(tool), scope });
            if (!result?.success) {
                llmaShowToast(result?.error || 'Failed to save tool', 'error');
                return;
            }
            definitionSaved = true;
            llmaToolToggleVersion++;
            for (let [field, value] of submitted) {
                if (!session.configFields.includes(field)) session.baseline.set(field, value);
            }
        }
        if (config) {
            let result = await llmaRequest('LLMAssistantSetToolConfig', { toolId: id, config: JSON.stringify(config) });
            if (!result?.success) throw new Error('Tool configuration was not saved');
            session.config = config;
            for (let field of session.configFields) session.baseline.set(field, submitted.get(field));
        }
        if (session === llmaToolSession && !llmaToolDraftDirty()) {
            llmaDiscardToolEditor();
        }
        llmaShowToast('Tool saved', 'success');
    } catch {
        llmaShowToast(definitionSaved ? 'Tool saved, but its configuration was not saved.' : 'Failed to save tool', 'error');
    }
    finally {
        try {
            if (definitionSaved) await llmaLoadTools();
        }
        finally {
            release();
            if (llmaToolEditorWrites.get(id) === finished) llmaToolEditorWrites.delete(id);
            llmaUpdateToolRowLocks();
            session.saving = false;
            if (session === llmaToolSession) save.disabled = false;
        }
    }
}

async function llmaDeleteTool(id) {
    if (!id) return;
    const tool = LLMAState.tools.find(t => t.id === id);
    if (tool?.isBuiltIn) { llmaShowToast('Cannot delete built-in tool', 'info'); return; }
    if (!confirm(`Delete tool "${tool?.name || id}"?`)) return;
    try {
        const payload = { toolId: id };
        if (tool?._scope) payload.scope = tool._scope;
        const result = await llmaRequest('LLMAssistantDeleteTool', payload);
        if (result && result.success === false) {
            llmaShowToast(result.error || 'Failed to delete tool', 'error');
            return;
        }
        if (llmaEditingToolId == id) document.getElementById('llma-tool-editor').style.display = 'none';
        await llmaLoadTools();
        llmaShowToast('Tool deleted', 'info');
    } catch {
        llmaShowToast('Failed to delete tool', 'error');
    }
}

async function llmaTestTool() {
    const id = document.getElementById('llma-tool-id')?.value?.trim();
    if (!id) { llmaShowToast('No tool to test', 'info'); return; }
    const argsText = document.getElementById('llma-tool-test-args')?.value?.trim() || '{}';
    let args;
    try {
        args = JSON.parse(argsText);
    } catch {
        llmaShowToast('Invalid JSON arguments', 'error');
        return;
    }
    const resultEl = document.getElementById('llma-tool-test-result');
    // Reassigned repeatedly (running -> result/error) — translate() directly, never class="translate".
    if (resultEl) resultEl.textContent = translate('Running...');
    try {
        const result = await llmaRequest('LLMAssistantExecuteTool', { toolId: id, arguments: JSON.stringify(args) });
        // Raw JSON tool output — data, never translated.
        if (resultEl) resultEl.textContent = JSON.stringify(result?.result || result, null, 2);
    } catch (ex) {
        // "Error:" is static chrome; the exception message is dynamic and never translated.
        if (resultEl) resultEl.textContent = `${translate('Error:')} ${ex?.message || String(ex)}`;
    }
}

// -- Setup Tools Tab --
function llmaSetupToolsTab() {
    document.getElementById('llma-tool-search')?.addEventListener('input', llmaFilterToolList);
    document.getElementById('llma-tool-status')?.addEventListener('change', llmaFilterToolList);
    document.getElementById('llma-create-tool-btn')?.addEventListener('click', llmaOpenCreateToolEditor);
    document.getElementById('llma-tool-save')?.addEventListener('click', llmaSaveToolFromEditor);
    document.getElementById('llma-tool-delete')?.addEventListener('click', () => llmaDeleteTool(llmaEditingToolId));
    document.getElementById('llma-tool-cancel')?.addEventListener('click', llmaDiscardToolEditor);
    document.getElementById('llma-tool-editor-close')?.addEventListener('click', llmaDiscardToolEditor);
    document.getElementById('llma-tool-test-run')?.addEventListener('click', llmaTestTool);
}

// -- Render Enabled Tools Checklist (Assistant Editor) --
function llmaRenderAssistantToolsChecklist(enabledToolIds) {
    const container = document.getElementById('llma-assist-tools');
    if (!container) return;

    const ids = Array.isArray(enabledToolIds) ? enabledToolIds : [];
    if (!LLMAState.tools.length) {
        container.innerHTML = `<div class="llma-tool-checklist-empty">${translate('No tools available. Create tools in the Tools tab first.')}</div>`;
        return;
    }

    let html = '<div class="llma-tool-checklist">';
    for (const tool of LLMAState.tools) {
        const checked = ids.includes(tool.id);
        const disabled = tool.enabled === false;
        html += `
            <label class="llma-tool-check${disabled ? ' global-disabled' : ''}" title="${disabled ? translate('Tool is globally disabled') : llmaEscapeHtml(tool.description || '')}">
                <input type="checkbox" class="llma-assist-tool-check" data-tool-id="${llmaEscapeHtml(tool.id)}" ${checked ? 'checked' : ''} ${disabled ? 'disabled' : ''}>
                <span class="llma-tool-check-name">${llmaEscapeHtml(tool.name || tool.id)}</span>
                ${tool.isBuiltIn ? `<span class="llma-builtin-badge">${translate('built-in')}</span>` : ''}
                ${tool.isDynamic ? `<span class="llma-scope-badge llma-scope-shared">${llmaEscapeHtml(tool.serverName || tool.source)}</span>` : ''}
            </label>`;
    }
    html += '</div>';
    container.innerHTML = html;
    // When the user toggles a tool on/off, the per-assistant config section needs to add/remove
    // that tool's config block. Re-render whatever the config section was last given.
    container.querySelectorAll('.llma-assist-tool-check').forEach(box => {
        box.addEventListener('change', () => {
            LLMAState._editingToolsTouched = true;
            // We pass null as assistant so the renderer rebuilds from current checklist state +
            // whatever values are currently in the form (preserved by reading from DOM first).
            llmaRenderAssistantToolConfig(null);
        });
    });
}

function llmaReadAssistantEnabledToolIds() {
    const boxes = document.querySelectorAll('.llma-assist-tool-check:checked');
    return Array.from(boxes).map(b => b.dataset.toolId);
}

// -- Per-assistant tool config (assistant editor) --
//
// Renders one config sub-form per enabled tool that opts into config (today: generate_image,
// file_write — the same set the global Tools tab supports, see LLMA_TOOLS_WITH_CONFIG above).
//
// Saved into `assistant.toolConfig[toolId]` on the assistant blob. Precedence at runtime
// (handled server-side by ToolConfigService): assistant config > user config > tool default.
//
// Calling with `assistant=null` re-renders from the live checklist + currently-typed values
// (so toggling a tool on/off doesn't blow away unsaved config from the other tools).
function llmaRenderAssistantToolConfig(assistant) {
    const container = document.getElementById('llma-asst-tool-config');
    if (!container) return;
    // Snapshot current form values BEFORE wiping, so toggling a tool checkbox doesn't lose
    // config the user has been typing into another tool's block.
    const liveValues = llmaSnapshotAssistantToolConfigForms();
    const baseValues = (assistant && assistant.toolConfig) || liveValues || {};
    const enabledIds = new Set(llmaReadAssistantEnabledToolIds());
    container.innerHTML = '';
    let renderedCount = 0;
    for (const toolId of LLMA_TOOLS_WITH_CONFIG) {
        if (!enabledIds.has(toolId)) continue;
        const tool = LLMAState.tools.find(t => t.id === toolId);
        if (!tool) continue;
        const block = document.createElement('div');
        block.className = 'llma-asst-tool-config-block';
        block.dataset.toolId = toolId;
        const heading = document.createElement('div');
        heading.className = 'llma-asst-tool-config-heading';
        heading.textContent = tool.name || toolId;
        block.appendChild(heading);
        const cfg = baseValues[toolId] || {};
        const inner = llmaBuildAssistantToolConfigInner(toolId, cfg);
        if (inner) block.appendChild(inner);
        container.appendChild(block);
        renderedCount++;
    }
    if (renderedCount === 0) {
        container.innerHTML = `<div class="llma-asst-tool-config-empty">${translate('No configurable tools enabled. Enable Generate Image or Write File above to set this assistant\'s defaults.')}</div>`;
    }
}

function llmaBuildAssistantToolConfigInner(toolId, config) {
    if (toolId === 'generate_image') {
        const wrap = document.createElement('div');
        wrap.innerHTML = `
            <label>${translate('Default image preset')}</label>
            <select class="llma-asst-cfg-input" data-key="defaultPreset"></select>
            <div class="llma-asst-tool-config-help">${translate('When this assistant generates an image without picking a preset, it uses this one. Leave blank to fall back to your account default.')}</div>
        `;
        const sel = wrap.querySelector('select');
        llmaPopulateAssistantPresetSelect(sel, config.defaultPreset || '');
        return wrap;
    }
    if (toolId === 'file_write') {
        const wrap = document.createElement('div');
        wrap.innerHTML = `
            <label>${translate('Extra allowed extensions')}</label>
            <input type="text" class="llma-asst-cfg-input" data-key="extraExtensions" placeholder="py, html, css">
            <div class="llma-asst-tool-config-help">${translate('Comma-separated. Always allowed:')} <code>md, json, txt, yaml, yml, csv, log</code>. ${translate('Anything you add here is in addition (only for this assistant).')}</div>
        `;
        const input = wrap.querySelector('input');
        if (Array.isArray(config.extraExtensions)) {
            input.value = config.extraExtensions.join(', ');
        }
        return wrap;
    }
    return null;
}

async function llmaPopulateAssistantPresetSelect(sel, currentValue) {
    sel.innerHTML = `<option value="">${translate('(use account default)')}</option>`;
    // Save and the initial dirty snapshot must see the override even before the catalog arrives.
    let current = currentValue ? new Option(currentValue, currentValue, true, true) : null;
    if (current) sel.add(current);
    try {
        const res = await llmaRequest('LLMAssistantGetImagePresets', {});
        const presets = Array.isArray(res?.presets) ? res.presets : [];
        for (const p of presets) {
            const opt = document.createElement('option');
            opt.value = p.title;
            opt.textContent = p.description ? `${p.title} — ${p.description}` : p.title;
            if (current && p.title == currentValue) current.textContent = opt.textContent;
            else sel.appendChild(opt);
        }
    } catch { /* Keep the saved override, even if its preset is no longer available. */ }
}

// Snapshots whatever's currently typed into the per-assistant config forms, so re-renders
// (eg from toggling a tool checkbox) don't wipe in-progress edits.
function llmaSnapshotAssistantToolConfigForms() {
    const out = {};
    document.querySelectorAll('#llma-asst-tool-config .llma-asst-tool-config-block').forEach(block => {
        const toolId = block.dataset.toolId;
        if (!toolId) return;
        const cfg = {};
        block.querySelectorAll('.llma-asst-cfg-input').forEach(input => {
            const key = input.dataset.key;
            if (!key) return;
            if (toolId === 'file_write' && key === 'extraExtensions') {
                const exts = (input.value || '').split(',').map(s => s.trim().replace(/^\./, '')).filter(Boolean);
                if (exts.length) cfg[key] = exts;
            } else {
                const val = (input.value || '').trim();
                if (val) cfg[key] = val;
            }
        });
        if (Object.keys(cfg).length > 0) out[toolId] = cfg;
    });
    return out;
}

// Returns the per-assistant tool config object to ship in the assistant save payload.
// Empty/all-defaults yields undefined so we don't pollute the assistant blob.
function llmaSerializeAssistantToolConfig() {
    const snap = llmaSnapshotAssistantToolConfigForms();
    return Object.keys(snap).length > 0 ? snap : undefined;
}
