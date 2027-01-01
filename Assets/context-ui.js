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
    reservedOutput:   { label: 'Reply reserve',       color: 'var(--light-border)' },
    instructions:     { label: 'Instructions & notes', color: 'var(--emphasis)' },
    toolDefinitions:  { label: 'Tools',               color: 'var(--backend-running)' },
    workingMemory:    { label: 'Working memory',      color: 'var(--backend-disabled)' },
    recentTurns:      { label: 'Recent messages',     color: 'var(--border-color)' },
    olderHistory:     { label: 'Older history',       color: 'var(--backend-errored)' },
    memoryNotes:      { label: 'Memory notes',        color: 'var(--text-soft)' },
    skillsIndex:      { label: 'Skills index',        color: 'var(--backend-idle)' },
    projectInstructions: { label: 'Project instructions', color: 'var(--backend-waiting)' },
    documents:        { label: 'Documents',           color: 'var(--text-strong)' },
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
    openInspector(tab = 'budget') {
        if (!LLMAState.activeThreadId) {
            llmaShowToast(translate('Open a chat first.'), 'info');
            return;
        }
        if (!this.overlay) {
            this.buildOverlay();
        }
        this.overlay.style.display = '';
        this.overlay.querySelector('.llma-modal-close').focus();
        this.showTab(tab);
    }

    /** Builds the dialog once: a header, three section tabs and a body the loaders fill. */
    buildOverlay() {
        if (this.overlay) {
            return;
        }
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
        document.getElementById('llma-container').appendChild(this.overlay);
        llmaA11y.setupTabList(this.overlay.querySelector('.llma-modal-tabs'), '[data-ctx-tab]', null);
    }

    /** Closes the inspector. */
    close() {
        if (this.overlay) {
            if (!this.discardMemory()) {
                return;
            }
            this.request = {};
            this.overlay.style.display = 'none';
            document.getElementById('llma-ctx-open')?.focus();
        }
    }

    /** A tab switch, unpin or close would replace the editor. */
    discardMemory() {
        if (this.memoryDirty && !confirm(translate('Discard unsaved memory changes?'))) {
            return false;
        }
        this.memoryDirty = false;
        return true;
    }

    /** Switches the inspector to a section and loads it. */
    showTab(tab) {
        if (!this.discardMemory()) {
            return;
        }
        this.request = {};
        this.tab = tab;
        for (let button of this.overlay.querySelectorAll('[data-ctx-tab]')) {
            let selected = button.dataset.ctxTab == tab;
            button.classList.toggle('active', selected);
            button.setAttribute('aria-selected', selected);
            button.tabIndex = selected ? 0 : -1;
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
            let request = this.request;
            this.loadCompactions().then(data => {
                if (request == this.request && data) {
                    this.renderMemory();
                }
                else if (request == this.request && body) {
                    body.textContent = translate('Could not load memory.');
                }
            });
        }
    }

    /** The chat's thread id, or null when there is none to inspect. */
    threadId() {
        return LLMAState.activeThreadId || null;
    }

    // ---- budget -----------------------------------------------------------------------------------------

    /** Fetches the reply's budget breakdown and draws it. */
    async loadBudget() {
        let request = this.request;
        let thread = this.threadId();
        let model = LLMAState.currentModel;
        let body = document.getElementById('llma-context-body');
        if (!body) {
            return;
        }
        let reply = null;
        try {
            let limit = LLMAState.threadParams[thread]?.maxContextMessages;
            reply = await llmaRequest('LLMAssistantGetContextBudget', { threadId: thread, model, ...(limit > 0 ? { maxContextMessages: limit } : {}) });
        }
        catch (ex) {
            reply = null;
        }
        if (!body.isConnected || request != this.request || thread != this.threadId() || model != LLMAState.currentModel) {
            return;
        }
        if (!reply?.success) {
            body.innerHTML = `<div class="text-danger p-2">${llmaEscapeHtml(reply?.error || translate('Could not load the budget.'))}</div>`;
            return;
        }
        this.renderBudget(reply);
    }

    /** Keep observed last-turn timing separate from estimates for an unsent request. */
    replyPerformance() {
        let last = LLMAState.messages.slice().reverse().find(m => m.role == 'assistant');
        let usage = last?.meta?.usage;
        if (!usage || !Number.isFinite(usage.turnMs) || usage.turnMs <= 0 || usage.incomplete) {
            return '';
        }
        let rows = [
            [translate('Model'), llmaEscapeHtml(last.meta.model || '')],
            [translate('Total time'), (usage.turnMs / 1000).toFixed(2) + ' s'],
            [translate('Output tokens per second'), (usage.completionTokens * 1000 / usage.turnMs).toFixed(1)],
            [translate('Model requests'), Number(usage.rounds)]
        ];
        if (Number.isFinite(usage.firstOutputMs)) {
            rows.splice(1, 0, [translate('First output'), (usage.firstOutputMs / 1000).toFixed(2) + ' s']);
        }
        return '<details class="llma-reply-more my-2"><summary>' + translate('Last reply performance') + '</summary>'
            + rows.map(([label, value]) => '<div class="d-flex justify-content-between gap-2 small"><span>' + label
                + '</span><span class="text-break">' + value + '</span></div>').join('')
            + '<div class="small text-muted">' + translate('First output includes reasoning and tool calls. Total time and average speed include tools and approval waits.') + '</div></details>';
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
        let total = budget.estimatedTokens ?? slices.reduce((sum, s) => sum + (s.granted || 0), 0);
        let bar = '';
        if (window_ > 0) {
            for (let slice of slices) {
                let width = Math.max(0, (slice.granted || 0)) / window_ * 100;
                if (width <= 0) {
                    continue;
                }
                let meta = LLMA_BUDGET_SLICES[slice.name] || { label: slice.name, color: 'var(--text-soft)' };
                let trimmed = (slice.granted || 0) < (slice.wanted || 0) ? ' llma-ctx-slice-trimmed' : '';
                bar += `<div class="llma-ctx-slice${trimmed}" style="width:${width.toFixed(2)}%;background:${meta.color}" title="${llmaEscapeHtml(meta.label)}: ${slice.granted} / ${slice.wanted}"></div>`;
            }
        }
        let rows = slices.map(slice => {
            let meta = LLMA_BUDGET_SLICES[slice.name] || { label: slice.name, color: 'var(--text-soft)' };
            let trimmed = (slice.granted || 0) < (slice.wanted || 0);
            return `<li class="d-flex align-items-center gap-2 py-1">`
                + `<span class="llma-ctx-swatch" style="background:${meta.color}"></span>`
                + `<span class="flex-grow-1">${translate(meta.label)}</span>`
                + `<span class="small text-muted">${(slice.granted || 0).toLocaleString()} / ${(slice.wanted || 0).toLocaleString()}</span>`
                + (trimmed ? `<span class="badge text-bg-warning">${translate('trimmed')}</span>` : '')
                + `</li>`;
        }).join('');
        let notes = [];
        if (budget.deferredTools > 0) {
            notes.push('<div class="small mb-1">' + translate('Tools available on demand') + ' ' + Number(budget.deferredTools)
                + ' · ' + translate('Tool token target') + ' ' + Number(budget.toolBudget).toLocaleString() + '</div>');
        }
        if (budget.residentKvTarget > 0) {
            notes.push('<div class="small mb-1">' + translate('Current cache target') + ' ' + Number(budget.residentKvTarget).toLocaleString()
                + ' ' + translate('tokens') + '</div>');
        }
        if (window_ > 0 && budget.fits === false) {
            notes.push(`<div class="alert alert-warning py-1 px-2 small">${translate('The request does not fit the window even after trimming. The oldest messages are left out, or the chat is summarized first.')}</div>`);
        }
        if (budget.historyTrimmed) {
            notes.push(`<div class="small text-warning">${translate('{0} older messages are left out of this reply to fit. The chat keeps them.').replace('{0}', budget.historyOverflow || '')}</div>`);
        }
        if (budget.messageLimitOmitted > 0) {
            notes.push(`<div class="small text-warning">${translate('{0} earlier messages are omitted by the message limit. The chat keeps them.').replace('{0}', budget.messageLimitOmitted)}</div>`);
        }
        if (budget.wouldCompact) {
            notes.push(`<div class="small text-info">${translate('The chat is long enough that the start of it would be summarized first.')}</div>`);
        }
        if (window_ <= 0) {
            notes.push(`<div class="small text-muted">${translate('This model does not say how large its window is, so there is no fill to show.')}</div>`);
        }
        body.innerHTML = `<div class="p-2">`
            + `<div class="d-flex justify-content-between small mb-1"><span>${llmaEscapeHtml(reply.model || '')}</span><span>${window_ > 0 ? `${(total).toLocaleString()} / ${window_.toLocaleString()} ${translate('tokens')}` : `${total.toLocaleString()} ${translate('tokens')}`}</span></div>`
            + `<div class="small mb-1">${translate('Next request estimate, excluding unsent text and attachments')}`
            + (window_ > 0 ? ` · ${Math.round(100 * total / window_)}% · ${Math.abs(window_ - total).toLocaleString()} ${translate(total > window_ ? 'tokens over' : 'tokens remaining')}` : '') + '</div>'
            + `<div class="small llma-draft-count"></div>`
            + `<div class="llma-ctx-stacked">${bar}</div>`
            + `<div class="small text-end mt-1">${translate('Allocated / requested')}</div>`
            + `<ul class="list-unstyled mb-2">${rows}</ul>`
            + notes.join('')
            + this.replyPerformance()
            + `<div class="small text-muted">${translate('Estimates at this model\'s measured token rate; the reply\'s own reserve is kept back.')}</div>`
            + `</div>`;
        let draft = document.getElementById('llma-char-count')?.textContent;
        if (draft) {
            body.querySelector('.llma-draft-count').textContent = translate('Unsent text') + ' ' + draft;
        }
        let compact = llmaCodeMode.action(body.firstElementChild, 'Summarize older messages', async () => {
            if (LLMAState.isGenerating || !confirm(translate('Summarize older messages in this chat now? This uses the selected model.'))) {
                return;
            }
            compact.disabled = true;
            await llmaContext.compact();
            if (compact.isConnected && this.overlay.style.display != 'none') {
                this.showTab('summaries');
            }
        });
        compact.disabled = LLMAState.isGenerating || llmaContext.compacting;
    }

    // ---- summaries and working memory ------------------------------------------------------------------

    /** Fetches the compactions reply (summaries, prune mark, working memory) and keeps it for the other sections. */
    async loadCompactions() {
        let request = this.request;
        let thread = this.threadId();
        let reply = null;
        try {
            reply = await llmaRequest('LLMAssistantGetCompactions', { threadId: this.threadId() });
        }
        catch (ex) {
            reply = null;
        }
        if (request != this.request || thread != this.threadId()) {
            return null;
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
        let request = this.request;
        let data = await this.loadCompactions();
        if (!body.isConnected || request != this.request) {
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
                + `<span class="flex-grow-1 small">${llmaEscapeHtml(when)} · ${record.messageCount} ${translate('messages')} · ${llmaEscapeHtml(record.model || '')}${active}</span>`
                + `<button type="button" class="basic-button btn-sm llma-ctx-edit">${translate('Edit')}</button>`
                + `<button type="button" class="basic-button btn-sm llma-ctx-undo">${translate('Undo')}</button>`
                + `</div>`
                + `<div class="llma-ctx-summary small pt-1">${llmaEscapeHtml((record.summary || '').slice(0, 600))}${(record.summary || '').length > 600 ? '…' : ''}</div>`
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
        let previousSearch = body.querySelector('.llma-generated-search')?.value || '';
        let pinned = memory.pinned || [];
        let fields = [['goal', 'Goal'], ['constraints', 'Constraints'], ['decisions', 'Decisions'], ['preferences', 'Preferences'], ['errors', 'Known errors']];
        let notes = fields.map(([key, label]) => {
            let value = key == 'goal' ? memory.goal || '' : (memory[key] || []).join('\n');
            return `<label class="d-block my-2">${translate(label)}
                <textarea class="form-control form-control-sm" data-note="${key}" rows="2">${llmaEscapeHtml(value)}</textarea></label>`;
        }).join('');
        let generated = (data.compactions || []).filter(record => record.memoryActive && record.workingMemoryUpdate && typeof record.workingMemoryUpdate == 'object');
        let generatedHtml = generated.map(record => {
            let update = record.workingMemoryUpdate;
            let rows = fields.map(([key, label]) => {
                let value = key == 'goal' ? update.goal || '' : (Array.isArray(update[key]) ? update[key].join('\n') : '');
                return `<label class="d-block my-2">${translate(label)}<textarea class="form-control form-control-sm" data-generated-note="${key}" rows="2">${llmaEscapeHtml(value)}</textarea></label>`;
            }).join('');
            let when = record.createdAt ? new Date(record.createdAt).toLocaleString() : '';
            return `<details class="llma-generated-memory mt-2" data-compaction="${llmaEscapeHtml(record.id)}"><summary>${translate('Generated notes from summary')} · ${llmaEscapeHtml(when)} · ${llmaEscapeHtml(record.model || '')}<strong class="llma-generated-matches"></strong></summary>${rows}`
                + `<button type="button" class="basic-button btn-sm llma-generated-save">${translate('Save generated notes')}</button></details>`;
        }).join('');
        let pinnedHtml = pinned.length == 0
            ? `<div class="small text-muted">${translate('No pinned messages. Pin one from its actions under the message.')}</div>`
            : `<ul class="list-group list-group-flush">${pinned.map(p => `<li class="list-group-item bg-transparent d-flex align-items-start gap-2">`
                + `<span class="flex-grow-1 small">[${llmaEscapeHtml(p.role || '')}] ${llmaEscapeHtml((p.text || '').slice(0, 300))}</span>`
                + `<button type="button" class="basic-button btn-sm llma-mem-unpin" data-pin="${llmaEscapeHtml(p.messageId)}">${translate('Unpin')}</button></li>`).join('')}</ul>`;
        body.innerHTML = `<div class="p-2">`
            + `<div class="small fw-bold mb-1">${translate('What the model sees')}</div>`
            + (section ? `<pre class="llma-mem-section small">${llmaEscapeHtml(section)}</pre>` : `<div class="small text-muted">${translate('Nothing yet: the memory fills as the chat works and as summaries are written.')}</div>`)
            + `<div class="small fw-bold mt-2 mb-1">${translate('Pinned messages')}</div>${pinnedHtml}`
            + (generatedHtml ? `<div class="small fw-bold mt-2">${translate('Generated notes')}</div>`
                + `<div class="small">${translate('Saving edits changes these notes on every branch that uses the same summary. The summary text and earlier messages stay unchanged.')}</div>`
                + `<label class="d-block small mt-2">${translate('Find generated notes')}<input class="form-control form-control-sm llma-generated-search" type="search"></label>`
                + `<div class="small text-muted llma-generated-count" role="status"></div>${generatedHtml}` : '')
            + `<div class="small text-muted mt-2">${translate('Stored for this chat. Enter one item per line in lists. A stored goal overrides generated goals; leave it blank to use the latest generated goal. Generated notes stay separate.')}</div>${notes}`
            + `<details><summary>${translate('Advanced · Stored notes (JSON)')}</summary><textarea class="form-control llma-mem-json" rows="10" spellcheck="false">${llmaEscapeHtml(JSON.stringify(memory, null, 2))}</textarea></details>`
            + `<div class="d-flex gap-2 pt-1"><button type="button" class="basic-button btn-sm llma-mem-save">${translate('Save memory')}</button>`
            + `<span class="small text-muted align-self-center">${translate('Edits are cut to the memory\'s caps; the open tasks and touched files are not stored here.')}</span></div>`
            + `</div>`;
        for (let button of body.querySelectorAll('.llma-mem-unpin')) {
            button.addEventListener('click', () => this.unpin(button.dataset.pin));
        }
        let raw = body.querySelector('.llma-mem-json');
        let inputs = body.querySelectorAll('[data-note]');
        let generatedEditors = body.querySelectorAll('.llma-generated-memory');
        let search = body.querySelector('.llma-generated-search');
        if (search) {
            // Filter source editors only. A fact may appear in several summaries, even after a later correction.
            search.value = previousSearch;
            search.oninput = () => {
                let query = search.value.trim().toLowerCase();
                let count = 0;
                for (let editor of generatedEditors) {
                    let matches = [];
                    for (let [key, label] of fields) {
                        let input = editor.querySelector(`[data-generated-note="${key}"]`);
                        if (query && input.value.toLowerCase().includes(query)) {
                            matches.push(translate(label));
                        }
                    }
                    editor.hidden = !!query && !matches.length;
                    editor.querySelector('.llma-generated-matches').textContent = matches.length ? ' · ' + matches.join(', ') : '';
                    if (!editor.hidden) {
                        count++;
                    }
                }
                body.querySelector('.llma-generated-count').textContent = query ? `${translate('Matching summaries')}: ${count} / ${generatedEditors.length}` : '';
            };
            search.oninput();
        }
        let disableGenerated = () => {
            for (let editor of generatedEditors) {
                for (let control of editor.querySelectorAll('textarea, button')) control.disabled = true;
            }
        };
        // Only one editor owns a draft at once. Preserve stored commands and pins.
        raw.oninput = () => {
            this.memoryDirty = true;
            disableGenerated();
            for (let input of inputs) {
                input.disabled = true;
            }
        };
        for (let input of inputs) {
            input.oninput = () => {
                this.memoryDirty = true;
                disableGenerated();
                raw.readOnly = true;
                let draft = JSON.parse(raw.value);
                draft[input.dataset.note] = input.dataset.note == 'goal' ? input.value : input.value.split('\n').map(line => line.trim()).filter(Boolean);
                raw.value = JSON.stringify(draft, null, 2);
            };
        }
        body.querySelector('.llma-mem-save').addEventListener('click', () => this.saveMemory());
        for (let editor of generatedEditors) {
            for (let input of editor.querySelectorAll('textarea')) {
                input.addEventListener('input', () => {
                    this.memoryDirty = true;
                    search.disabled = true;
                    raw.disabled = true;
                    for (let stored of inputs) stored.disabled = true;
                    body.querySelector('.llma-mem-save').disabled = true;
                    for (let other of generatedEditors) {
                        if (other != editor) {
                            for (let control of other.querySelectorAll('textarea, button')) control.disabled = true;
                        }
                    }
                });
            }
            editor.querySelector('.llma-generated-save').addEventListener('click', () => this.saveGeneratedMemory(editor));
        }
    }

    /** Save one generated update, rejecting stale content or a branch that no longer contains its summary. */
    async saveGeneratedMemory(editor) {
        let record = (this.compactions?.compactions || []).find(item => item.id == editor.dataset.compaction);
        if (!record || this.compactions?.threadId != this.threadId()) {
            llmaShowToast(translate('Reopen memory for the selected chat.'), 'error');
            return;
        }
        let update = {};
        for (let input of editor.querySelectorAll('[data-generated-note]')) {
            update[input.dataset.generatedNote] = input.dataset.generatedNote == 'goal' ? input.value : input.value.split('\n').map(line => line.trim()).filter(Boolean);
        }
        let request = this.request;
        let snapshot = JSON.stringify(update);
        let reply = await llmaUserAction(() => llmaRequest('LLMAssistantUpdateCompaction', { threadId: this.threadId(), compactionId: record.id, workingMemoryUpdate: update, expectedWorkingMemoryUpdate: record.workingMemoryUpdate }), translate('Could not save generated notes'));
        let now = {};
        for (let input of editor.querySelectorAll('[data-generated-note]')) {
            now[input.dataset.generatedNote] = input.dataset.generatedNote == 'goal' ? input.value : input.value.split('\n').map(line => line.trim()).filter(Boolean);
        }
        if (reply?.success && request == this.request && snapshot == JSON.stringify(now)) {
            this.memoryDirty = false;
            llmaShowToast(translate('Generated notes saved.'), 'success');
            if (await this.loadCompactions() && request == this.request && !this.memoryDirty) this.renderMemory();
        }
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
        if (this.compactions?.threadId != this.threadId()) {
            llmaShowToast(translate('Reopen memory for the selected chat.'), 'error');
            return;
        }
        let request = this.request;
        let original = textarea.value;
        let reply = await llmaUserAction(() => llmaRequest('LLMAssistantSetWorkingMemory', { threadId: this.threadId(), workingMemory: parsed }), translate('Could not save the memory'));
        if (reply?.success && request == this.request && textarea.value == original) {
            this.memoryDirty = false;
            llmaShowToast(translate('Working memory saved.'), 'success');
            if (await this.loadCompactions() && request == this.request && !this.memoryDirty) {
                this.renderMemory();
            }
        }
    }

    /** Unpins a message from the working memory. */
    async unpin(messageId) {
        if (!this.discardMemory()) {
            return;
        }
        let reply = await llmaUserAction(() => llmaRequest('LLMAssistantPinMessage', { threadId: this.threadId(), messageId: messageId, pinned: false }), translate('Could not unpin the message'));
        if (reply?.success && this.tab == 'memory' && await this.loadCompactions() && !this.memoryDirty) {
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
        this.dirty = false;
    }

    /** Fills the tab: the model picker and the editor for the model picked (the chat's own model first). */
    async load() {
        let host = document.getElementById('llma-model-profiles');
        if (this.model && this.dirty && host?.querySelector('#llma-profile-editor')) {
            return;
        }
        if (!host) {
            return;
        }
        let models = LLMAState.availableModels || [];
        let previous = host.querySelector('#llma-profile-model');
        if (previous && llmaModelSelect2Ready() && window.$(previous).data('select2')) {
            window.$(previous).select2('destroy');
        }
        if (models.length == 0) {
            host.innerHTML = `<div class="text-muted p-2">${translate('No models are available yet. Add an LLM backend under Server > Backends first.')}</div>`;
            return;
        }
        let current = LLMAState.currentModel && models.some(m => m.id == LLMAState.currentModel) ? LLMAState.currentModel : models[0].id;
        if (!this.model || !models.some(m => m.id == this.model)) {
            this.model = current;
            this.scope = 'personal';
        }
        let options = models.map(m => `<option value="${llmaEscapeHtml(m.id)}"${m.id == this.model ? ' selected' : ''}>${llmaEscapeHtml(m.id)}</option>`).join('');
        host.innerHTML = `<div class="d-flex flex-wrap align-items-center gap-2 p-2">
            <label class="mb-0 fw-semibold" for="llma-profile-model">${translate('Model overrides')}</label>
            <select id="llma-profile-model" class="form-select form-select-sm flex-grow-1" style="width:15rem;min-width:0" aria-describedby="llma-profile-hint">${options}</select>
            </div><div id="llma-profile-hint" class="small text-muted px-2">${translate('Changes apply only to this model. Choosing a model here keeps your chat model unchanged.')}</div>
            <div id="llma-profile-editor"></div>`;
        if (llmaModelPages.paged) {
            llmaInitModelSelect2(document.getElementById('llma-profile-model'));
        }
        document.getElementById('llma-profile-model').addEventListener('change', event => {
            if (event.target.value == this.model) {
                return;
            }
            if (!this.canDiscard()) {
                event.target.value = this.model;
                if (llmaModelPages.paged && llmaModelSelect2Ready()) {
                    window.$(event.target).trigger('change.select2');
                }
                return;
            }
            this.model = event.target.value;
            this.select();
        });
        await this.select();
    }

    /** Reads the picked model's profile and draws the editor. */
    async select(advanced = false) {
        let request = ++this.profileRequest;
        let modelId = this.model;
        let editor = document.getElementById('llma-profile-editor');
        if (!editor || !modelId) {
            return;
        }
        this.data = null;
        this.dirty = false;
        editor.innerHTML = `<div class="text-muted p-2" role="status">${translate('Loading…')}</div>`;
        let reply = null;
        try {
            reply = await llmaRequest('LLMAssistantGetContextProfile', { modelId });
        }
        catch (ex) {
            reply = null;
        }
        if (!editor.isConnected || request != this.profileRequest || this.model != modelId) {
            return;
        }
        if (!reply?.success || reply.model != modelId) {
            editor.innerHTML = `<div class="text-danger p-2" role="alert">${llmaEscapeHtml(reply?.error || translate('Could not load the profile.'))}</div>
                <button type="button" class="basic-button btn-sm">${translate('Retry')}</button>`;
            editor.querySelector('button').onclick = () => this.select(advanced);
            return;
        }
        // This response has already passed the selection and request checks. Update only
        // this model, so no late full-settings fetch can undo a newer save or another edit.
        if (LLMAState.settings) {
            let overrides = { ...reply.shared, ...reply.personal };
            let profiles = { ...LLMAState.settings.modelContext, [modelId]: overrides };
            if (!Object.keys(overrides).length) delete profiles[modelId];
            LLMAState.settings.modelContext = profiles;
            llmaContext.updateBar();
        }
        this.data = reply;
        this.loadLayer(reply.canWriteShared ? this.scope : 'personal');
        this.render(advanced);
    }

    /** Only explicit values belong in a write. */
    loadLayer(scope) {
        this.scope = scope;
        this.draft = { ...this.data[scope] };
        this.dirty = false;
    }

    /** Check before leaving a modified scope. */
    canDiscard() {
        return !this.dirty || confirm(translate('Discard unsaved changes?'));
    }

    /** Name the value that would take effect after clearing this override. */
    inheritedFrom(key) {
        if (this.scope == 'personal' && this.data.shared?.[key] != null) {
            return translate('Shared model');
        }
        if (key == 'contextWindow' && !this.data.inherited[this.scope].contextWindow) {
            return translate('Model limit');
        }
        return ['contextWindow', 'autoCompact', 'compactThreshold'].includes(key)
            ? translate('All models') : translate('Built-in');
    }

    /** Keep booleans and an automatic window readable in the inheritance controls. */
    displayValue(key, value) {
        if (typeof value == 'boolean') {
            return value ? translate('On') : translate('Off');
        }
        if (key == 'contextWindow' && value == 0) {
            return translate('Auto');
        }
        return String(value);
    }

    /** Keep core input controls, with a visible source and a named action to clear each override. */
    row(field) {
        let key = field.key;
        let id = 'llma-profile-' + key;
        let inherited = this.data.inherited[this.scope][key];
        let value = this.draft[key] ?? inherited;
        let limits = this.data.limits[key];
        let control = limits
            ? llmaSettingsForms.number(id, field.label, field.hint, value, limits.min, limits.max, key == 'compactThreshold' ? 0.0001 : 1)
            : llmaSettingsForms.checkbox(id, field.label, field.hint, value);
        let personal = this.data.personal?.[key];
        let mine = this.scope == 'shared' && personal != null
            ? ` · ${translate('Yours')}: ${llmaEscapeHtml(this.displayValue(key, personal))}` : '';
        let reset = translate('Use inherited') + ' (' + this.displayValue(key, inherited) + ')';
        return `<div data-profile-row="${key}">
            <div class="d-flex flex-wrap align-items-center gap-2 py-1">
                <div class="flex-grow-1" style="min-width:0">${control}</div>
                <div class="small text-muted" id="${id}-source">
                    <span>${translate('Inherited')} · ${this.inheritedFrom(key)}</span>
                    <button type="button" class="basic-button btn-sm" data-inherit="${key}" aria-label="${llmaEscapeHtml(reset + ' · ' + translate(field.label))}">${llmaEscapeHtml(reset)}</button>${mine}
                </div>
            </div>
        </div>`;
    }

    /** Reflect the actual override set, including returning to a previously saved value. */
    update(editor) {
        let saved = this.data[this.scope] || {};
        this.dirty = Object.keys(saved).length != Object.keys(this.draft).length
            || Object.keys(this.draft).some(key => this.draft[key] !== saved[key]);
        for (let button of editor.querySelectorAll('[data-inherit]')) {
            let own = Object.hasOwn(this.draft, button.dataset.inherit);
            button.previousElementSibling.classList.toggle('d-none', own);
            button.classList.toggle('d-none', !own);
        }
        // Keep manual /compact settings available even when automatic shortening is off.
        let threshold = editor.querySelector('[data-profile-row="compactThreshold"]');
        threshold.hidden = !editor.querySelector('#llma-profile-autoCompact').checked && threshold.querySelector('input').validity.valid;
        editor.querySelector('.llma-profile-save').disabled = !this.dirty;
        editor.querySelector('.llma-profile-reset').disabled = !Object.keys(saved).length;
    }

    /** Show the personal effective window separately from the layer being edited. */
    render(advanced = false) {
        let editor = document.getElementById('llma-profile-editor');
        if (!editor || !this.data) {
            return;
        }
        let basic = ['contextWindow', 'autoCompact', 'compactThreshold'];
        let fields = this.data.fields;
        let main = basic.map(key => this.row(fields.find(field => field.key == key))).join('');
        let extra = fields.filter(field => !basic.includes(field.key)).map(field => this.row(field)).join('');
        let windowText = this.data.window > 0 ? this.data.window.toLocaleString() + ' ' + translate('tokens') : translate('Unknown');
        let scopePicker = this.data.canWriteShared
            ? `<label class="mb-0" for="llma-profile-scope">${translate('Edit for')}</label>
                <select id="llma-profile-scope" class="form-select form-select-sm w-auto">
                    <option value="personal">${translate('Just me')}</option>
                    <option value="shared">${translate('Everyone')}</option>
                </select>`
            : `<span>${translate('Just me')}</span>`;
        editor.innerHTML = `<fieldset class="p-2" aria-label="${translate('Model overrides')}">
            <div class="d-flex flex-wrap align-items-center gap-2 pb-2 small">
                ${scopePicker}
                <span>${translate('Your saved window')}: <b>${windowText}</b></span>
                ${this.data.modelWindow > 0 && this.data.modelWindow != this.data.window ? `<span class="text-muted">${translate('Model limit')}: ${this.data.modelWindow.toLocaleString()}</span>` : ''}
            </div>
            ${this.scope == 'shared' ? `<p class="small mb-2">${translate('These defaults apply to everyone. Personal model overrides still take priority.')}</p>` : ''}
            ${main}
            <details id="llma-profile-advanced" class="llma-reply-more" ${advanced ? 'open' : ''}>
                <summary>${translate('Advanced model settings')}</summary>${extra}
            </details>
            <div class="d-flex flex-wrap gap-2 pt-2">
                <button type="button" class="basic-button btn-sm llma-profile-save">${this.scope == 'shared' ? translate('Save shared overrides') : translate('Save my overrides')}</button>
                <button type="button" class="basic-button btn-sm llma-profile-reset">${this.scope == 'shared' ? translate('Reset for everyone') : translate('Reset my overrides')}</button>
            </div></fieldset>`;
        let details = editor.querySelector('#llma-profile-advanced');
        for (let button of editor.querySelectorAll('[data-inherit]')) {
            let key = button.dataset.inherit;
            let input = document.getElementById('llma-profile-' + key);
            input.classList.add('llma-profile-field');
            input.dataset.field = key;
            input.setAttribute('aria-describedby', input.id + '-source');
            if (input.type == 'number') {
                input.required = true;
            }
            input.addEventListener('input', () => {
                this.draft[key] = input.type == 'checkbox' ? input.checked : input.valueAsNumber;
                this.update(editor);
            });
            button.onclick = () => {
                delete this.draft[key];
                let inherited = this.data.inherited[this.scope][key];
                if (input.type == 'checkbox') {
                    input.checked = inherited;
                }
                else {
                    input.value = inherited;
                }
                this.update(editor);
                input.focus();
            };
        }
        let scope = editor.querySelector('#llma-profile-scope');
        if (scope) {
            scope.value = this.scope;
            scope.onchange = () => {
                if (!this.canDiscard()) {
                    scope.value = this.scope;
                    return;
                }
                this.loadLayer(scope.value);
                this.render(details.open);
                editor.querySelector('#llma-profile-scope').focus();
            };
        }
        this.update(editor);
        editor.querySelector('.llma-profile-save').onclick = () => this.write(false);
        editor.querySelector('.llma-profile-reset').onclick = () => this.write(true);
    }

    /** Save only this scope's explicit overrides. Ignore replies for a model or dialog that has since changed. */
    async write(reset) {
        let editor = document.getElementById('llma-profile-editor');
        let form = editor.querySelector('fieldset');
        let details = editor.querySelector('#llma-profile-advanced');
        let request = this.profileRequest;
        let payload = { modelId: this.model, scope: this.scope };
        if (reset) {
            let prompt = this.scope == 'shared'
                ? translate('Remove shared overrides for {0} for everyone? Personal overrides are kept.')
                : translate('Remove your overrides for {0} and use inherited values?');
            if (!confirm(prompt.replace('{0}', this.model))) {
                return;
            }
        }
        else {
            for (let input of form.querySelectorAll('input[type=number]')) {
                if (!input.validity.valid) {
                    if (details.contains(input)) {
                        details.open = true;
                    }
                    input.reportValidity();
                    return;
                }
            }
            payload.values = { ...this.draft };
        }
        let route = reset ? 'LLMAssistantResetContextProfile' : 'LLMAssistantSaveContextProfile';
        form.disabled = true;
        try {
            let reply = await llmaUserAction(() => llmaRequest(route, payload), reset ? translate('Could not reset the profile') : translate('Could not save the profile'));
            if (!reply?.success || !form.isConnected || request != this.profileRequest || this.model != payload.modelId || this.scope != payload.scope) {
                return;
            }
            this.dirty = false;
            llmaShowToast(reset ? translate('Context profile reset.') : translate('Context profile saved.'), 'success');
            await this.select(details.open);
        }
        finally {
            form.disabled = false;
        }
    }
}

let llmaContextProfiles = new LLMAContextProfiles();
