/* ================================================================
   LLM Assistant - context-ui.js
   The context controller's face: the inspector (a chat's context
   budget, its compaction summaries and its working memory), the pin
   button on messages, and the per-model profile editor on the
   settings dialog's Models tab.
   ================================================================ */

'use strict';

/** Display names and colors for the budget slices, in the order ContextBudget reports them. */
const LLMA_BUDGET_SLICES = {
    reservedOutput:   { label: 'Reply reserve',       color: '#6c757d' },
    instructions:     { label: 'Instructions & notes', color: '#0d6efd' },
    toolDefinitions:  { label: 'Tools',               color: '#20c997' },
    workingMemory:    { label: 'Working memory',      color: '#fd7e14' },
    recentTurns:      { label: 'Recent messages',     color: '#6610f2' },
    olderHistory:     { label: 'Older history',       color: '#dc3545' },
    memoryNotes:      { label: 'Memory notes',        color: '#0dcaf0' },
    skillsIndex:      { label: 'Skills index',        color: '#198754' },
    projectInstructions: { label: 'Project instructions', color: '#ffc107' },
    documents:        { label: 'Documents',           color: '#6f42c1' },
};

/** Where a profile field's value comes from, for the editor's badges. */
const LLMA_PROFILE_SOURCES = {
    personal: 'yours',
    shared: 'shared',
    global: 'all chats',
    default: 'default',
};

/** The context inspector: one dialog with the chat's budget, its summaries and its working memory. */
class LLMAContextUI {
    constructor() {
        /** The open dialog's root element, or null. */
        this.overlay = null;
        /** Which section shows: 'budget', 'summaries' or 'memory'. */
        this.tab = 'budget';
        /** The last compactions reply, so the memory section can reuse it. */
        this.compactions = null;
    }

    /** Opens the inspector on a chat's context, on the budget section. Does nothing without a chat. */
    openInspector() {
        if (!LLMAState.activeThreadId) {
            llmaShowToast(translate('Open a chat first.'), 'info');
            return;
        }
        if (!this.overlay) {
            this.buildOverlay();
        }
        this.overlay.style.display = '';
        this.showTab('budget');
    }

    /** Builds the dialog once: a header, three section tabs and a body the loaders fill. */
    buildOverlay() {
        this.overlay = document.createElement('div');
        this.overlay.className = 'llma-overlay llma-context-overlay';
        this.overlay.style.display = 'none';
        this.overlay.setAttribute('role', 'dialog');
        this.overlay.setAttribute('aria-modal', 'true');
        this.overlay.setAttribute('aria-label', translate('Context'));
        this.overlay.innerHTML = `<div class="llma-modal llma-context-modal">`
            + `<div class="llma-modal-header"><h3 class="translate">Context</h3>`
            + `<button type="button" class="llma-modal-close" aria-label="${translate('Close')}">&times;</button></div>`
            + `<div class="llma-modal-tabs nav nav-tabs">`
            + `<button type="button" class="nav-link active" data-ctx-tab="budget">${translate('Budget')}</button>`
            + `<button type="button" class="nav-link" data-ctx-tab="summaries">${translate('Summaries')}</button>`
            + `<button type="button" class="nav-link" data-ctx-tab="memory">${translate('Memory')}</button>`
            + `</div><div class="llma-context-body" id="llma-context-body"></div></div>`;
        this.overlay.addEventListener('click', event => { if (event.target === this.overlay) this.close(); });
        this.overlay.querySelector('.llma-modal-close').addEventListener('click', () => this.close());
        for (let tab of this.overlay.querySelectorAll('[data-ctx-tab]')) {
            tab.addEventListener('click', () => this.showTab(tab.dataset.ctxTab));
        }
        document.body.appendChild(this.overlay);
    }

    /** Closes the inspector. */
    close() {
        if (this.overlay) {
            this.overlay.style.display = 'none';
        }
    }

    /** Switches the inspector to a section and loads it. */
    showTab(tab) {
        this.tab = tab;
        for (let button of this.overlay.querySelectorAll('[data-ctx-tab]')) {
            button.classList.toggle('active', button.dataset.ctxTab == tab);
        }
        let body = document.getElementById('llma-context-body');
        if (body) {
            body.innerHTML = `<div class="text-muted p-2">${translate('Loading…')}</div>`;
        }
        if (tab == 'budget') {
            this.loadBudget();
        }
        else if (tab == 'summaries') {
            this.loadSummaries();
        }
        else {
            this.loadCompactions().then(() => this.renderMemory());
        }
    }

    /** The chat's thread id, or null when there is none to inspect. */
    threadId() {
        return LLMAState.activeThreadId || null;
    }

    // ---- budget -----------------------------------------------------------------------------------------

    /** Fetches the reply's budget breakdown and draws it. */
    async loadBudget() {
        let body = document.getElementById('llma-context-body');
        if (!body) {
            return;
        }
        let reply = null;
        try {
            reply = await llmaRequest('LLMAssistantGetContextBudget', { threadId: this.threadId(), model: LLMAState.currentModel });
        }
        catch (ex) {
            reply = null;
        }
        if (!body.isConnected) {
            return;
        }
        if (!reply?.success) {
            body.innerHTML = `<div class="text-danger p-2">${llmaEscapeHtml(reply?.error || translate('Could not load the budget.'))}</div>`;
            return;
        }
        this.renderBudget(reply);
    }

    /** The stacked bar and the per-slice list of a budget reply. */
    renderBudget(reply) {
        let body = document.getElementById('llma-context-body');
        if (!body) {
            return;
        }
        let budget = reply.budget || {};
        let window_ = budget.window || reply.contextWindow || 0;
        let slices = budget.slices || [];
        let total = slices.reduce((sum, s) => sum + (s.granted || 0), 0);
        let pct = window_ > 0 ? Math.min(100, total / window_ * 100) : 0;
        let bar = '';
        if (window_ > 0) {
            for (let slice of slices) {
                let width = Math.max(0, (slice.granted || 0)) / window_ * 100;
                if (width <= 0) {
                    continue;
                }
                let meta = LLMA_BUDGET_SLICES[slice.name] || { label: slice.name, color: '#999' };
                let trimmed = (slice.granted || 0) < (slice.wanted || 0) ? ' llma-ctx-slice-trimmed' : '';
                bar += `<div class="llma-ctx-slice${trimmed}" style="width:${width.toFixed(2)}%;background:${meta.color}" title="${llmaEscapeHtml(meta.label)}: ${slice.granted} / ${slice.wanted}"></div>`;
            }
        }
        let rows = slices.map(slice => {
            let meta = LLMA_BUDGET_SLICES[slice.name] || { label: slice.name, color: '#999' };
            let trimmed = (slice.granted || 0) < (slice.wanted || 0);
            return `<li class="d-flex align-items-center gap-2 py-1">`
                + `<span class="llma-ctx-swatch" style="background:${meta.color}"></span>`
                + `<span class="flex-grow-1">${translate(meta.label)}</span>`
                + `<span class="small text-muted">${(slice.granted || 0).toLocaleString()} / ${(slice.wanted || 0).toLocaleString()}</span>`
                + (trimmed ? `<span class="badge text-bg-warning">${translate('trimmed')}</span>` : '')
                + `</li>`;
        }).join('');
        let notes = [];
        if (budget.fits === false) {
            notes.push(`<div class="alert alert-warning py-1 px-2 small">${translate('The request does not fit the window even after trimming. The oldest messages are left out, or the chat is summarized first.')}</div>`);
        }
        if (budget.historyTrimmed) {
            notes.push(`<div class="small text-warning">${translate('{0} older messages are left out of this reply to fit. The chat keeps them.').replace('{0}', budget.historyOverflow || '')}</div>`);
        }
        if (budget.wouldCompact) {
            notes.push(`<div class="small text-info">${translate('The chat is long enough that the start of it would be summarized first.')}</div>`);
        }
        if (window_ <= 0) {
            notes.push(`<div class="small text-muted">${translate('This model does not say how large its window is, so there is no fill to show.')}</div>`);
        }
        body.innerHTML = `<div class="p-2">`
            + `<div class="d-flex justify-content-between small mb-1"><span>${llmaEscapeHtml(reply.model || '')}</span><span>${window_ > 0 ? `${(total).toLocaleString()} / ${window_.toLocaleString()} ${translate('tokens')}` : `${total.toLocaleString()} ${translate('tokens')}`}</span></div>`
            + `<div class="llma-ctx-stacked">${bar}</div>`
            + `<ul class="list-unstyled mb-2">${rows}</ul>`
            + notes.join('')
            + `<div class="small text-muted">${translate('Estimates at this model\'s measured token rate; the reply\'s own reserve is kept back.')}</div>`
            + `</div>`;
    }

    // ---- summaries and working memory ------------------------------------------------------------------

    /** Fetches the compactions reply (summaries, prune mark, working memory) and keeps it for the other sections. */
    async loadCompactions() {
        let reply = null;
        try {
            reply = await llmaRequest('LLMAssistantGetCompactions', { threadId: this.threadId() });
        }
        catch (ex) {
            reply = null;
        }
        this.compactions = reply?.success ? reply : null;
        return this.compactions;
    }

    /** The Summaries section: every summary with view, edit and undo, what pruning did, and the working memory. */
    async loadSummaries() {
        let body = document.getElementById('llma-context-body');
        if (!body) {
            return;
        }
        let data = await this.loadCompactions();
        if (!body.isConnected) {
            return;
        }
        if (!data) {
            body.innerHTML = `<div class="text-danger p-2">${translate('Could not load the summaries.')}</div>`;
            return;
        }
        this.renderSummaries(data);
    }

    /** Draws the summaries list, the prune line and a link to the memory section. */
    renderSummaries(data) {
        let body = document.getElementById('llma-context-body');
        if (!body) {
            return;
        }
        let records = data.compactions || [];
        let prune = data.prune
            ? `<div class="small text-muted px-2 py-1">${translate('Old tool results before the newest kept messages are stubbed ({0} messages). The full results stay in the chat.')
                .replace('{0}', data.prune.messages)}</div>`
            : '';
        if (records.length == 0) {
            body.innerHTML = `<div class="p-2"><div class="text-muted">${translate('No summaries yet. When a long chat is shortened, its summaries are listed here and can be edited or undone.')}</div>${prune}</div>`;
            return;
        }
        let rows = records.map(record => {
            let when = record.createdAt ? new Date(record.createdAt).toLocaleString() : '';
            let active = record.active ? ` <span class="badge text-bg-primary">${translate('active')}</span>` : '';
            return `<li class="list-group-item bg-transparent" data-compaction="${llmaEscapeHtml(record.id)}">`
                + `<div class="d-flex align-items-center gap-2">`
                + `<span class="flex-grow-1 small">${llmaEscapeHtml(when)} · ${record.messageCount} ${translate('messages')} · ${record.model || ''}${active}</span>`
                + `<button type="button" class="basic-button btn-sm llma-ctx-edit">${translate('Edit')}</button>`
                + `<button type="button" class="basic-button btn-sm llma-ctx-undo">${translate('Undo')}</button>`
                + `</div>`
                + `<div class="llma-ctx-summary small text-secondary pt-1">${llmaEscapeHtml((record.summary || '').slice(0, 600))}${(record.summary || '').length > 600 ? '…' : ''}</div>`
                + `<div class="llma-ctx-editbox" style="display:none;">`
                + `<textarea class="form-control form-control-sm llma-ctx-summary-edit" rows="8">${llmaEscapeHtml(record.summary || '')}</textarea>`
                + `<div class="d-flex gap-2 pt-1"><button type="button" class="basic-button btn-sm llma-ctx-save">${translate('Save')}</button>`
                + `<button type="button" class="basic-button btn-sm llma-ctx-cancel">${translate('Cancel')}</button></div>`
                + `</div></li>`;
        }).join('');
        body.innerHTML = `<div class="p-2"><ul class="list-group list-group-flush">${rows}</ul>${prune}`
            + `<div class="small text-muted px-2 pt-1">${translate('Undo sends the covered messages whole again from the next reply. Pruned tool results stay stubbed; the chat keeps them.')}</div></div>`;
        for (let item of body.querySelectorAll('[data-compaction]')) {
            let id = item.dataset.compaction;
            item.querySelector('.llma-ctx-edit').addEventListener('click', () => {
                let box = item.querySelector('.llma-ctx-editbox');
                box.style.display = box.style.display == 'none' ? '' : 'none';
            });
            item.querySelector('.llma-ctx-cancel').addEventListener('click', () => {
                item.querySelector('.llma-ctx-editbox').style.display = 'none';
            });
            item.querySelector('.llma-ctx-save').addEventListener('click', () => this.saveCompaction(id, item));
            item.querySelector('.llma-ctx-undo').addEventListener('click', () => this.removeCompaction(id));
        }
    }

    /** Saves an edited summary's text, then reloads the list (the chat's marker may move). */
    async saveCompaction(id, item) {
        let summary = item.querySelector('.llma-ctx-summary-edit')?.value || '';
        let reply = await llmaUserAction(() => llmaRequest('LLMAssistantUpdateCompaction', { threadId: this.threadId(), compactionId: id, summary: summary }), translate('Could not save the summary'));
        if (reply?.success) {
            llmaShowToast(translate('Summary saved.'), 'success');
            await this.refreshThreadContext();
            await this.loadSummaries();
        }
    }

    /** Removes a summary after asking, then refreshes the chat's marker and the list. */
    async removeCompaction(id) {
        if (!confirm(translate('Undo this summary? The messages it covered are sent whole again from the next reply.'))) {
            return;
        }
        let reply = await llmaUserAction(() => llmaRequest('LLMAssistantRemoveCompaction', { threadId: this.threadId(), compactionId: id }), translate('Could not undo the summary'));
        if (reply?.success) {
            llmaShowToast(translate('Summary undone.'), 'success');
            await this.refreshThreadContext();
            await this.loadSummaries();
        }
    }

    /** Re-reads the chat so the compaction marker and the context bar match what is stored now. */
    async refreshThreadContext() {
        try {
            let result = await llmaRequest('LLMAssistantGetThread', { threadId: this.threadId() });
            if (result?.success && typeof llmaContext != 'undefined') {
                llmaContext.activeCompaction = result.activeCompaction || null;
                llmaContext.renderMarker();
                llmaContext.updateBar();
            }
        }
        catch (ex) {
            // The list above already says what happened; the marker catches up on the next load.
        }
    }

    // ---- working memory -------------------------------------------------------------------------------

    /** The Memory section: what the model is told, the stored notes for editing, and the pinned messages. */
    renderMemory() {
        let body = document.getElementById('llma-context-body');
        let data = this.compactions;
        if (!body || !data) {
            return;
        }
        let memory = data.workingMemory || {};
        let section = data.memorySection || '';
        let pinned = memory.pinned || [];
        let pinnedHtml = pinned.length == 0
            ? `<div class="small text-muted">${translate('No pinned messages. Pin one from its actions under the message.')}</div>`
            : `<ul class="list-group list-group-flush">${pinned.map(p => `<li class="list-group-item bg-transparent d-flex align-items-start gap-2">`
                + `<span class="flex-grow-1 small">[${llmaEscapeHtml(p.role || '')}] ${llmaEscapeHtml((p.text || '').slice(0, 300))}</span>`
                + `<button type="button" class="basic-button btn-sm llma-mem-unpin" data-pin="${llmaEscapeHtml(p.messageId)}">${translate('Unpin')}</button></li>`).join('')}</ul>`;
        body.innerHTML = `<div class="p-2">`
            + `<div class="small fw-bold mb-1">${translate('What the model sees')}</div>`
            + (section ? `<pre class="llma-mem-section small">${llmaEscapeHtml(section)}</pre>` : `<div class="small text-muted">${translate('Nothing yet: the memory fills as the chat works and as summaries are written.')}</div>`)
            + `<div class="small fw-bold mt-2 mb-1">${translate('Pinned messages')}</div>${pinnedHtml}`
            + `<div class="small fw-bold mt-2 mb-1">${translate('Stored notes (JSON)')}</div>`
            + `<textarea class="form-control form-control-sm llma-mem-json" rows="10" spellcheck="false">${llmaEscapeHtml(JSON.stringify(memory, null, 2))}</textarea>`
            + `<div class="d-flex gap-2 pt-1"><button type="button" class="basic-button btn-sm llma-mem-save">${translate('Save memory')}</button>`
            + `<span class="small text-muted align-self-center">${translate('Edits are cut to the memory\'s caps; the open tasks and touched files are not stored here.')}</span></div>`
            + `</div>`;
        for (let button of body.querySelectorAll('.llma-mem-unpin')) {
            button.addEventListener('click', () => this.unpin(button.dataset.pin));
        }
        body.querySelector('.llma-mem-save').addEventListener('click', () => this.saveMemory());
    }

    /** Saves the edited working-memory JSON. */
    async saveMemory() {
        let textarea = document.querySelector('.llma-mem-json');
        let parsed = null;
        try {
            parsed = JSON.parse(textarea?.value || '');
        }
        catch (ex) {
            llmaShowToast(`${translate('That is not valid JSON.')}`, 'error');
            return;
        }
        if (parsed === null || typeof parsed != 'object' || Array.isArray(parsed)) {
            llmaShowToast(translate('The memory must be a JSON object.'), 'error');
            return;
        }
        let reply = await llmaUserAction(() => llmaRequest('LLMAssistantSetWorkingMemory', { threadId: this.threadId(), workingMemory: parsed }), translate('Could not save the memory'));
        if (reply?.success) {
            llmaShowToast(translate('Working memory saved.'), 'success');
            await this.loadCompactions();
            this.renderMemory();
        }
    }

    /** Unpins a message from the working memory. */
    async unpin(messageId) {
        let reply = await llmaUserAction(() => llmaRequest('LLMAssistantPinMessage', { threadId: this.threadId(), messageId: messageId, pinned: false }), translate('Could not unpin the message'));
        if (reply?.success) {
            await this.loadCompactions();
            this.renderMemory();
        }
    }

    /** Pins or unpins a message from its action bar: reads the memory to see which way it goes. */
    async togglePin(msgId) {
        if (!this.threadId()) {
            return;
        }
        let reply = null;
        try {
            reply = await llmaRequest('LLMAssistantGetWorkingMemory', { threadId: this.threadId() });
        }
        catch (ex) {
            reply = null;
        }
        if (!reply?.success) {
            llmaShowToast(reply?.error || translate('Could not read the working memory.'), 'error');
            return;
        }
        let pinned = (reply.workingMemory?.pinned || []).some(p => p.messageId == msgId);
        let result = await llmaUserAction(() => llmaRequest('LLMAssistantPinMessage', { threadId: this.threadId(), messageId: msgId, pinned: !pinned }), translate('Could not change the pin'));
        if (result?.success) {
            llmaShowToast(pinned ? translate('Message unpinned.') : translate('Message pinned to the working memory.'), 'success');
        }
    }
}

let llmaContextUI = new LLMAContextUI();

/** The per-model context profile editor on the settings dialog's Models tab. */
class LLMAContextProfiles {
    constructor() {
        /** The model being edited, its profile reply, the draft of unsaved values, and the layer they would write to. */
        this.model = null;
        this.profileRequest = 0;
        this.data = null;
        this.draft = {};
        this.scope = 'personal';
    }

    /** Fills the tab: the model picker and the editor for the model picked (the chat's own model first). */
    async load() {
        let host = document.getElementById('llma-model-profiles');
        if (!host) {
            return;
        }
        let models = LLMAState.availableModels || [];
        if (models.length == 0) {
            host.innerHTML = `<div class="text-muted p-2">${translate('No models are available yet. Add an LLM backend under Server > Backends first.')}</div>`;
            return;
        }
        let current = LLMAState.currentModel && models.some(m => m.id == LLMAState.currentModel) ? LLMAState.currentModel : models[0].id;
        if (!this.model || !models.some(m => m.id == this.model)) {
            this.model = current;
        }
        let options = models.map(m => `<option value="${llmaEscapeHtml(m.id)}"${m.id == this.model ? ' selected' : ''}>${llmaEscapeHtml(m.id)}</option>`).join('');
        host.innerHTML = `<div class="d-flex align-items-center gap-2 p-2 border-bottom">`
            + `<label class="small mb-0" for="llma-profile-model">${translate('Model')}</label>`
            + `<select id="llma-profile-model" class="form-select form-select-sm flex-grow-1">${options}</select>`
            + `<span class="small text-muted">${translate('Context profile: how much of the window a reply may use, and when a long chat is shortened.')}</span></div>`
            + `<div id="llma-profile-editor"><div class="text-muted p-2">${translate('Loading…')}</div></div>`;
        document.getElementById('llma-profile-model').addEventListener('change', event => {
            this.model = event.target.value;
            this.select();
        });
        await this.select();
    }

    /** Reads the picked model's profile and draws the editor. */
    async select() {
        let request = ++this.profileRequest;
        let editor = document.getElementById('llma-profile-editor');
        if (!editor || !this.model) {
            return;
        }
        editor.innerHTML = `<div class="text-muted p-2">${translate('Loading…')}</div>`;
        let reply = null;
        try {
            reply = await llmaRequest('LLMAssistantGetContextProfile', { modelId: this.model });
        }
        catch (ex) {
            reply = null;
        }
        if (!editor.isConnected || request != this.profileRequest) {
            return;
        }
        if (!reply?.success) {
            editor.innerHTML = `<div class="text-danger p-2">${llmaEscapeHtml(reply?.error || translate('Could not load the profile.'))}</div>`;
            return;
        }
        this.data = reply;
        this.draft = { ...(reply.values || {}) };
        this.scope = 'personal';
        this.render();
    }

    /** Draws the field rows, the layer badges and the save/reset buttons. */
    render() {
        let editor = document.getElementById('llma-profile-editor');
        if (!editor || !this.data) {
            return;
        }
        let fields = this.data.fields || [];
        let rows = fields.map(field => {
            let key = field.key;
            let value = this.draft[key];
            let source = LLMA_PROFILE_SOURCES[this.data.sources?.[key]] || this.data.sources?.[key] || 'default';
            let input;
            if (key == 'autoCompact') {
                input = `<input type="checkbox" class="form-check-input llma-profile-field" data-field="${key}"${value ? ' checked' : ''}>`;
            }
            else {
                input = `<input type="number" class="form-control form-control-sm llma-profile-field" data-field="${key}" value="${value ?? ''}" step="any">`;
            }
            return `<div class="d-flex align-items-center gap-2 py-1 border-bottom">`
                + `<div class="flex-grow-1"><div class="small">${translate(field.label)}</div><div class="small text-muted">${translate(field.hint)}</div></div>`
                + `<span class="badge text-bg-secondary llma-profile-source" data-field="${key}">${translate(source)}</span>`
                + input + `</div>`;
        }).join('');
        let windowText = this.data.window > 0
            ? `${this.data.window.toLocaleString()} ${translate('tokens')}${this.data.modelWindow > 0 ? ` (${translate('model says')} ${this.data.modelWindow.toLocaleString()})` : ''}`
            : translate('unknown');
        let scopePicker = this.data.canWriteShared
            ? `<select id="llma-profile-scope" class="form-select form-select-sm" style="width:auto;">`
                + `<option value="personal" selected>${translate('My settings')}</option>`
                + `<option value="shared">${translate('Shared (all users)')}</option></select>`
            : '';
        editor.innerHTML = `<div class="p-2">`
            + `<div class="d-flex align-items-center gap-2 pb-2 small">`
            + `<span>${translate('Window')}: <b>${windowText}</b></span>${scopePicker}`
            + `<span class="text-muted">${translate('The badge shows which layer the value comes from.')}</span></div>`
            + rows
            + `<div class="d-flex gap-2 pt-2">`
            + `<button type="button" class="basic-button btn-sm llma-profile-save">${translate('Save')}</button>`
            + `<button type="button" class="basic-button btn-sm llma-profile-reset">${translate('Reset this layer')}</button>`
            + `</div></div>`;
        for (let input of editor.querySelectorAll('.llma-profile-field')) {
            input.addEventListener('input', () => {
                let key = input.dataset.field;
                this.draft[key] = input.type == 'checkbox' ? input.checked : (input.value === '' ? null : Number(input.value));
            });
        }
        editor.querySelector('#llma-profile-scope')?.addEventListener('change', event => { this.scope = event.target.value; });
        editor.querySelector('.llma-profile-save').addEventListener('click', () => this.save());
        editor.querySelector('.llma-profile-reset').addEventListener('click', () => this.reset());
    }

    /** Saves the draft to the chosen layer. */
    async save() {
        let values = {};
        for (let [key, value] of Object.entries(this.draft)) {
            if (value !== null && value !== undefined && value !== '') {
                values[key] = value;
            }
        }
        let reply = await llmaUserAction(() => llmaRequest('LLMAssistantSaveContextProfile', { modelId: this.model, scope: this.scope, values: values }), translate('Could not save the profile'));
        if (reply?.success) {
            llmaShowToast(translate('Context profile saved.'), 'success');
            await this.select();
        }
    }

    /** Removes this layer's entry for the model, so the layers below apply again. */
    async reset() {
        if (!confirm(translate('Remove this layer\'s context settings for {0}? The layers below apply again.').replace('{0}', this.model))) {
            return;
        }
        let reply = await llmaUserAction(() => llmaRequest('LLMAssistantResetContextProfile', { modelId: this.model, scope: this.scope }), translate('Could not reset the profile'));
        if (reply?.success) {
            llmaShowToast(translate('Context profile reset.'), 'success');
            await this.select();
        }
    }
}

let llmaContextProfiles = new LLMAContextProfiles();
