/** Thinking requests and the independent display preferences for reasoning returned by a model. */
class LLMAThinking {
    setup() {
        this.button = document.getElementById('llma-thinking-toggle-btn');
        this.menu = document.getElementById('llma-thinking-popover');
        this.mode = document.getElementById('llma-thinking-mode');
        this.level = document.getElementById('llma-thinking-effort');
        LLMAState.thinkingMode = llmaLoadThinkingMode();
        this.mode.value = LLMAState.thinkingMode;
        this.button.addEventListener('click', () => this.toggle());
        this.mode.addEventListener('change', () => {
            LLMAState.thinkingMode = this.mode.value;
            llmaSaveThinkingMode(LLMAState.thinkingMode);
            this.refresh();
        });
        this.level.addEventListener('change', () => this.effort = this.level.value);
        for (let [key, id, initial] of [['showReasoning', 'llma-show-reasoning', true], ['expandLive', 'llma-expand-live', false], ['expandDone', 'llma-expand-done', false]]) {
            let box = document.getElementById(id);
            LLMAState[key] = initial;
            try {
                let saved = localStorage.getItem('llma.' + key);
                if (saved != null) LLMAState[key] = saved == 'true';
            } catch { /* Browser storage is optional. */ }
            box.checked = LLMAState[key];
            box.addEventListener('change', () => {
                LLMAState[key] = box.checked;
                try { localStorage.setItem('llma.' + key, String(box.checked)); } catch { /* Session only. */ }
                this.refresh();
                if (key != 'showReasoning') {
                    for (let block of document.querySelectorAll('#llma-container .llma-think')) {
                        if (block.classList.contains('llma-think-live') == (key == 'expandLive')) block.open = box.checked;
                    }
                }
            });
        }
        this.refresh();
    }

    /** Never claim that asking for reasoning guarantees the provider exposes it. */
    refresh() {
        let model = LLMAState.availableModels.find(m => m.id == LLMAState.currentModel);
        let local = model?.provider == 'hartsy-local';
        let control = model?.metadata?.thinkingControl;
        let disabled = control == 'disabled' || model?.provider == 'anthropic';
        this.mode.disabled = disabled;
        this.button.classList.toggle('on', !disabled && this.mode.value == 'on');
        this.button.classList.toggle('off', !disabled && this.mode.value == 'off');
        this.button.querySelector('.llma-thinking-toggle-label').textContent = disabled ? translate('Display') : this.mode.selectedIndex == 0 ? translate('Auto') : this.mode.selectedOptions[0].text;
        this.button.setAttribute('aria-label', translate('Thinking') + ' ' + this.button.querySelector('.llma-thinking-toggle-label').textContent);
        document.getElementById('llma-effort-row').hidden = !local || this.mode.value != 'on';
        document.getElementById('llma-thinking-support').textContent = disabled
            ? translate('This backend does not send thinking requests. You can still display reasoning it returns.')
            : local ? translate('Only models with a compatible template honor these requests. Effort applies to supported local models.')
            : control == 'effort' ? translate('This backend requests high effort for On and none for Off. The model may reject unsupported levels.')
            : translate('The model and backend must support thinking. Only returned reasoning can be displayed.');
        document.getElementById('llma-container').classList.toggle('llma-hide-reasoning', !LLMAState.showReasoning);
        document.getElementById('llma-expand-live').disabled = !LLMAState.showReasoning;
        document.getElementById('llma-expand-done').disabled = !LLMAState.showReasoning;
    }

    toggle() {
        if (this.menu.style.display != 'none') return this.close();
        llmaCloseAllPopovers(this.menu);
        this.refresh();
        this.menu.style.display = '';
        this.button.setAttribute('aria-expanded', 'true');
        this.cleanup = llmaPopoverClickAway(this.menu, this.button, () => this.close());
        (this.mode.disabled ? document.getElementById('llma-show-reasoning') : this.mode).focus();
    }

    close() {
        if (!this.menu || this.menu.style.display == 'none') return;
        if (this.menu.contains(document.activeElement)) this.button.focus();
        this.menu.style.display = 'none';
        this.button.setAttribute('aria-expanded', 'false');
        this.cleanup?.();
    }
}

/** Inspect the system message or try unsaved instructions through the same request builder as chat. */
class LLMAInstructions {
    revision = 0;
    viewRevision = 0;

    setup() {
        this.overlay = document.getElementById('llma-instructions-overlay');
        this.view = document.getElementById('llma-inspect-view');
        this.text = document.getElementById('llma-inspect-text');
        this.status = document.getElementById('llma-inspect-source');
        this.sections = document.getElementById('llma-inspect-sections');
        this.copy = document.getElementById('llma-inspect-copy');
        this.editButton = document.getElementById('llma-inspect-edit');
        document.getElementById('llma-instructions-btn').addEventListener('click', () => this.open());
        document.getElementById('llma-inspect-close').addEventListener('click', () => this.close());
        this.view.addEventListener('change', () => this.show());
        this.editButton.addEventListener('click', () => this.edit(this.assistantId));
        this.copy.addEventListener('click', async () => {
            try {
                await navigator.clipboard.writeText(this.text.textContent);
                llmaShowToast('System prompt copied', 'success');
            } catch {
                llmaShowToast('Select the prompt to copy it manually.', 'info');
            }
        });
        document.getElementById('llma-instr-preview').addEventListener('click', () => this.previewDraft());
        document.getElementById('llma-asst-editor').addEventListener('input', e => {
            if (e.target.id != 'llma-instr-test-input') this.refreshSource();
        });
    }

    edit(id) {
        let assistant = LLMAState.assistants.find(a => a.id == id);
        if (!assistant) return llmaShowToast('Assistant unavailable', 'error');
        if (this.isOpen()) this.close();
        llmaOpenSettings();
        document.querySelector('.llma-modal-tab[data-tab="assistants"]').click();
        llmaShowAssistantEditor(assistant);
        setTimeout(() => document.getElementById('llma-instr-area').focus(), LLMA_CONSTANTS.MODAL_FOCUS_DELAY_MS + 20);
    }

    isOpen() {
        return this.overlay && this.overlay.style.display != 'none';
    }

    close() {
        this.viewRevision++;
        this.overlay.style.display = 'none';
        this.text.textContent = '';
        this.sections.replaceChildren();
    }

    open() {
        llmaCloseAllPopovers();
        this.overlay.style.display = '';
        this.view.replaceChildren(new Option(translate('Preview next chat message'), 'next'));
        if (this.last && this.last.threadId == LLMAState.activeThreadId) {
            this.view.add(new Option(translate('Last prepared request'), 'last'));
            this.view.value = 'last';
        }
        if (this.lastSecond && this.lastSecond.threadId == LLMAState.activeThreadId) {
            this.view.add(new Option(translate('Last request for model B'), 'lastSecond'));
        }
        if (llmaIsCompareActive()) this.view.add(new Option(translate('Preview model B'), 'second'));
        this.show();
    }

    /** The server chooses the winner, including inherited and model-specific variants. */
    description(data) {
        let source = data.source;
        let variant = source.kind != 'Default';
        let inherited = source.sourceId && source.sourceId != data.assistantId;
        return [data.model, source.mode, inherited ? source.assistant : null, inherited ? translate('Inherited from') + ' ' + source.name : source.name,
            source.scope, variant ? translate('Overrides default') + ' (' + source.kind + ' ' + source.pattern + ')' : translate('Default')].filter(Boolean).join(' · ');
    }

    /** Mirror the pending settings a first send will apply when it creates its chat. */
    options(message, mode) {
        let forced = llmaPickerExtractForceTool(message.trim());
        let options = llmaBuildPayload(forced ? forced.message : message, mode);
        if (forced) {
            options.forceToolId = forced.toolId;
        }
        if (llmaIsCompareActive()) {
            options.models = [LLMAState.currentModel, LLMAState.compareModelB];
        }
        options.assistantId = llmaChatAssistantId();
        if (!options.threadId) {
            if (typeof LLMAState.activeThreadToolsEnabled == 'boolean') options.toolsEnabled = LLMAState.activeThreadToolsEnabled;
            if (llmaCodeMode.isCode) {
                options.mode = 'code';
                options.workspaceId = llmaCodeMode.pendingWorkspace || 'user:default';
                if (llmaCodeMode.pendingProject) {
                    options.projectId = llmaCodeMode.pendingProject.id;
                    options.expectedProjectRevision = llmaCodeMode.pendingProject.revision;
                }
            }
        }
        return options;
    }

    /** Show how much of the window goes to each part and which messages survived fitting. */
    showBudget(data) {
        let budget = data.budget;
        // Compare lanes report the prepared message list without a token breakdown.
        let slices = budget?.slices || [];
        if (!slices.length && !data.history?.length) {
            return;
        }
        let titles = {
            instructions: translate('Instructions'), toolDefinitions: translate('Tool definitions'),
            workingMemory: translate('Working memory'), recentTurns: translate('Recent messages'),
            olderHistory: translate('Earlier messages'), reservedOutput: translate('Reserved for the reply')
        };
        let details = document.createElement('details');
        details.className = 'llma-inspect-tools';
        let summary = document.createElement('summary');
        if (slices.length) {
            let total = budget.estimatedTokens.toLocaleString();
            let limit = budget.window > 0 ? ' / ' + budget.window.toLocaleString() : '';
            summary.textContent = translate('Estimated context including reply') + ' · ' + total + limit + ' ' + translate('tokens');
        }
        else {
            summary.textContent = translate('Prepared messages') + ' · ' + data.history.length;
        }
        let list = document.createElement('dl');
        list.className = 'llma-budget-breakdown';
        list.tabIndex = 0;
        list.setAttribute('aria-label', slices.length ? translate('Estimated tokens by component') : translate('Messages included in order'));
        let largest = Math.max(1, ...slices.map(item => item.granted));
        for (let item of slices) {
            let name = document.createElement('dt');
            name.textContent = titles[item.name] || item.name;
            let value = document.createElement('dd');
            value.className = 'llma-budget-cost';
            value.style.setProperty('--share', (100 * item.granted / largest) + '%');
            value.textContent = item.granted.toLocaleString();
            if (item.wanted > item.granted) {
                value.textContent += ' · ' + (item.wanted - item.granted).toLocaleString() + ' ' + translate('omitted');
            }
            list.append(name, value);
        }
        if (data.history?.length) {
            let caption = document.createElement('dt');
            caption.className = 'llma-budget-history';
            caption.textContent = translate('Messages included in order') + ' · ' + data.history.length;
            list.append(caption);
        }
        for (let message of data.history || []) {
            let row = document.createElement('dd');
            row.className = 'llma-budget-history';
            row.textContent = message.role + ' · ' + message.characters.toLocaleString() + ' ' + translate('characters');
            if (message.attachments) {
                row.textContent += ' · ' + message.attachments + ' ' + translate('attachments');
            }
            if (message.calls) {
                row.textContent += ' · ' + message.calls + ' ' + translate('tool calls');
            }
            list.append(row);
        }
        let note = document.createElement('p');
        note.textContent = slices.length
            ? translate('Estimates use the prepared text. Media, model formatting and later tool calls can change actual usage.')
            : translate('No token estimate is available for this request.');
        if (budget?.residentKvTarget > 0) {
            note.textContent += ' ' + translate('Target under memory pressure') + ' · ' + budget.residentKvTarget.toLocaleString() + ' ' + translate('tokens');
        }
        if (budget?.omittedMedia > 0) {
            note.textContent += ' · ' + translate('Earlier attachments omitted from this request') + ' · ' + budget.omittedMedia.toLocaleString();
        }
        details.append(summary, note, list);
        this.sections.append(details);
    }

    async show() {
        let revision = ++this.viewRevision;
        this.status.textContent = translate('Preparing instructions…');
        this.text.textContent = '';
        this.sections.replaceChildren();
        this.copy.disabled = this.editButton.disabled = true;
        try {
            let isPreview = this.view.value == 'next' || this.view.value == 'second';
            let pendingAttachments = isPreview && (LLMAState.attachedImage || llmaChatDocuments.hasPending());
            let options = this.options(document.getElementById('llma-input').value, 'chat');
            if (this.view.value == 'second') options.model = LLMAState.compareModelB;
            let data = this.view.value == 'last' ? this.last : this.view.value == 'lastSecond' ? this.lastSecond : await llmaRequest('LLMAssistantPreviewInstructions', options);
            if (revision != this.viewRevision) return;
            if (data.error) throw new Error(data.error);
            this.assistantId = data.assistantId;
            this.status.textContent = this.description(data) + ' · ' + translate('Tools') + ' ' + data.tools;
            if (pendingAttachments) {
                this.status.textContent += ' · ' + translate('This preview and its token estimate exclude pending attachments. Check the prepared request after sending.');
            }
            if (data.wouldCompact) this.status.textContent += ' · ' + translate('History may be shortened before sending.');
            this.text.textContent = data.prompt || '';
            this.showBudget(data);
            if (data.omittedTools?.length) {
                let details = document.createElement('details');
                details.className = 'llma-inspect-tools';
                let summary = document.createElement('summary');
                summary.textContent = translate('Tools omitted for this request') + ' (' + data.omittedTools.length + ')';
                let note = document.createElement('p');
                note.textContent = translate('To send all enabled tools, turn off Smart Tool Selection in Settings > Context by model > Advanced model settings.');
                let ids = document.createElement('ul');
                ids.className = 'llma-inspect-ids';
                ids.tabIndex = 0;
                ids.setAttribute('aria-label', summary.textContent);
                if (data.budget?.toolBudget) {
                    note.textContent = translate('The model can request these tools with find_tools.') + ' '
                        + translate('Approximate tool token target') + ' ' + data.budget.toolBudget + '. ' + note.textContent;
                }
                for (let id of data.omittedTools) {
                    let item = document.createElement('li');
                    item.textContent = id;
                    ids.append(item);
                }
                details.append(summary, note, ids);
                this.sections.append(details);
            }
            if (data.toolDescriptions?.length) {
                let details = document.createElement('details');
                details.className = 'llma-inspect-tools';
                let summary = document.createElement('summary');
                summary.textContent = translate('Tool descriptions sent to the model') + ' (' + data.toolDescriptions.length + ')';
                let note = document.createElement('p');
                note.textContent = translate('These descriptions are sent before a tool runs. SwarmUI Docs only lists or reads files when called. Earlier results may still be in chat history.');
                let list = document.createElement('dl');
                list.tabIndex = 0;
                list.setAttribute('aria-label', summary.textContent);
                for (let tool of data.toolDescriptions) {
                    let name = document.createElement('dt');
                    name.textContent = tool.id;
                    let description = document.createElement('dd');
                    description.textContent = tool.description;
                    list.append(name, description);
                }
                details.append(summary, note, list);
                this.sections.append(details);
            }
            this.copy.disabled = !data.prompt;
            this.editButton.disabled = false;
            for (let part of data.sections || []) {
                let button = document.createElement('button');
                button.className = 'basic-button me-1 mb-1';
                button.textContent = translate(part.label);
                button.addEventListener('click', () => {
                    let range = document.createRange();
                    range.setStart(this.text.firstChild, part.start);
                    range.setEnd(this.text.firstChild, part.end);
                    window.getSelection().removeAllRanges();
                    window.getSelection().addRange(range);
                    this.text.scrollTop += range.getBoundingClientRect().top - this.text.getBoundingClientRect().top - 12;
                });
                this.sections.append(button);
            }
        } catch (error) {
            if (revision == this.viewRevision) this.status.textContent = error.message || String(error);
        }
    }

    draftOptions() {
        let name = document.getElementById('llma-asst-name').value.trim() || translate('New Assistant');
        let data = this.options('', llmaActiveInstrTab);
        data.assistantId = llmaEditingAsstId;
        data.draft = llmaReadAssistantDraft(name);
        if (llmaEditingAsstId != llmaChatAssistantId()) {
            data = { model: data.model, assistantId: data.assistantId, draft: data.draft, instructionId: llmaActiveInstrTab,
                enableThinking: data.enableThinking, thinkingEffort: data.thinkingEffort };
        }
        return data;
    }

    /** Avoid sending the whole history or starting inference while typing. */
    refreshSource() {
        clearTimeout(this.timer);
        let revision = ++this.revision;
        let status = document.getElementById('llma-instr-source');
        status.textContent = '';
        document.getElementById('llma-draft-prompt').hidden = true;
        document.getElementById('llma-instr-test-result').textContent = '';
        this.timer = setTimeout(async () => {
            try {
                let options = this.draftOptions();
                let { id, name, instructions, extends: parent } = options.draft;
                let data = await llmaRequest('LLMAssistantPreviewInstructions', { ...options, draft: { id, name, instructions, extends: parent }, sourceOnly: true });
                if (revision != this.revision) return;
                if (!data.source) throw new Error(data.error);
                status.textContent = this.description(data);
                let override = data.source.kind != 'Default';
                status.classList.toggle('llma-winner', override);
                for (let row of document.querySelectorAll('#llma-instr-variants .llma-variant-row')) {
                    let matches = override && data.source.sourceId == data.assistantId
                        && row.querySelector('.llma-variant-kind').value == data.source.kind.toLowerCase()
                        && row.querySelector('.llma-variant-pattern').value.trim().toLowerCase() == data.source.pattern.toLowerCase();
                    row.classList.toggle('llma-winner', matches);
                    if (matches) row.closest('details').open = true;
                }
            } catch (error) {
                if (revision == this.revision) status.textContent = error.message || String(error);
            }
        }, 300);
    }

    async previewDraft() {
        let output = document.getElementById('llma-draft-prompt');
        let revision = this.revision;
        output.hidden = !output.hidden;
        if (output.hidden) return;
        output.textContent = translate('Preparing instructions…');
        try {
            let data = await llmaRequest('LLMAssistantPreviewInstructions', this.draftOptions());
            if (revision == this.revision) output.textContent = data.error || data.prompt || translate('Empty system message');
        } catch (error) {
            if (revision == this.revision) output.textContent = error.message || String(error);
        }
    }

    async runTest() {
        let sample = document.getElementById('llma-instr-test-input').value.trim();
        if (!sample) return llmaShowToast('Enter a sample message first', 'info');
        let output = document.getElementById('llma-instr-test-result');
        let run = document.getElementById('llma-instr-test-run');
        if (run.disabled) return;
        run.disabled = true;
        let revision = this.revision;
        output.textContent = translate('Running…');
        try {
            let data = await llmaRequest('LLMAssistantPreviewInstructions', { ...this.draftOptions(), sampleInput: sample });
            if (revision == this.revision) output.textContent = data.error || data.response || translate('No text returned. Tool calls are not executed in tests.');
        } catch (error) {
            if (revision == this.revision) output.textContent = error.message || String(error);
        } finally {
            run.disabled = false;
        }
    }
}

const llmaThinking = new LLMAThinking();
const llmaInstructions = new LLMAInstructions();
