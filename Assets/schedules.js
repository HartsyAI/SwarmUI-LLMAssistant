/** Task manager. Simple schedules and advanced tasks share the same controls and stored IDs. */
class LLMASchedulesSettings {

    constructor() {
        /** The schedules as the server sent them. */
        this.items = [];
        /** The tools a schedule can be given: [{id, name}]. */
        this.toolChoices = [];
        /** The most schedules a user may have. */
        this.max = 20;
        /** The schedule being edited, or null for a new one (or when the editor is closed). */
        this.editing = null;
        /** Whether the editor is open. */
        this.editorOpen = false;
        this.revision = 0;
        this.notices = new Set();
        this.unread = new Set();
        this.linked = new Set();
        this.lastTyping = 0;
        this.pendingId = null;
    }

    /** A historical receipt in a conversation. Opening it always retrieves the current task from the user's account. */
    card(result, callId) {
        let card = createDiv(null, 'llma-task-card');
        card.dataset.callId = callId;
        card.innerHTML = `<svg width="23" height="23" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.7" stroke-linecap="round" aria-hidden="true"><circle cx="12" cy="12" r="9"/><path d="M12 7v5l-3 3"/></svg>
            <div><strong>${escapeHtml(result.title || translate('Task'))}</strong>
            <div class="small">${result.enabled ? translate('Active') : translate('Off')} · ${escapeHtml(result.when || '')}</div></div>
            <button type="button" class="basic-button ms-auto">${translate('Open')}</button>`;
        card.querySelector('button').addEventListener('click', () => this.show(result.id));
        return card;
    }

    /** Opens the manager from a chat or the sidebar. Preserve unsaved edits unless explicitly discarded. */
    show(id = null) {
        if (this.editorOpen && id && this.editing?.id != id) {
            if (!confirm(translate('Discard current task edits?'))) {
                return;
            }
            this.closeEditor();
        }
        this.pendingId = this.editorOpen ? null : id;
        llmaOpenSettings();
        let tab = document.querySelector('.llma-modal-tab[data-tab="schedules"]');
        if (!tab.classList.contains('active')) {
            tab.click();
        }
    }

    /** Occupancy signal, never the text being typed. */
    typing(event) {
        // Ignore restored drafts, queued sends, commands and synthetic input events.
        if (!event.isTrusted || !event.target.value.trim() || document.activeElement != event.target) {
            return;
        }
        let id = LLMAState.activeThreadId;
        if (this.linked.has(id) && (this.typingThread != id || this.typingLeaf != LLMAState.activeLeafId || Date.now() - this.lastTyping >= 8000)) {
            this.lastTyping = Date.now();
            this.typingThread = id;
            this.typingLeaf = LLMAState.activeLeafId;
            this.checkNotices(id);
        }
    }

    /** Poll only for lightweight notice IDs, never prompts or messages. */
    async checkNotices(typingThreadId = null) {
        if ((!typingThreadId && this.checking) || document.hidden || !document.getElementById('llma-container')?.getClientRects().length) {
            return;
        }
        this.checking = (this.checking || 0) + 1;
        try {
            let reply = await llmaRequest('LLMAssistantGetSchedules', { summaryOnly: true, typingThreadId });
            this.linked = new Set(reply.linkedThreadIds || []);
            let next = new Set();
            let approval = 0;
            let leaf = LLMAState.activeLeafId;
            let leaves = new Map();
            for (let item of reply.notices || []) {
                let key = item.id + '/' + item.at;
                next.add(key);
                if (item.status == 'approval') {
                    approval++;
                }
                else if (item.status == 'linked' && item.threadId == LLMAState.activeThreadId) {
                    if (item.leafId == leaf || LLMAState.messages.some(message => message.id == item.leafId)) {
                        this.unread.delete(key);
                    }
                    else if (!this.notices.has(key) || this.unread.has(key)) {
                        // Keep the badge and retry later when the user is typing, editing or generating.
                        this.unread.add(key);
                        if (item.leafId && !LLMAState.allNodes?.some(message => message.id == item.leafId)) {
                            leaves.set(item.leafId, key);
                        }
                    }
                }
                else if (!this.notices.has(key)) {
                    this.unread.add(key);
                }
            }
            this.notices = next;
            this.unread = new Set([...this.unread].filter(key => next.has(key)));
            this.showCount(this.unread.size + approval);
            let safe = () => !LLMAState.isGenerating && LLMAState.activeLeafId == leaf
                && !LLMAState.messages.some(m => m.unsaved) && !document.querySelector('#llma-messages textarea') && !document.getElementById('llma-input')?.value;
            if (leaves.size && safe()) {
                await llmaReloadActiveThread(thread => safe() && leaves.has(thread.activeLeafId));
                for (let message of LLMAState.messages) {
                    this.unread.delete(leaves.get(message.id));
                }
                this.showCount(this.unread.size + approval);
            }
        }
        catch {
            // Offline or session expired. Leave the last known count until the next pass.
        }
        finally {
            this.checking--;
        }
    }

    /** New notices and pending approvals in the sidebar. */
    showCount(count) {
        document.getElementById('llma-task-alerts').textContent = count ? String(count) : '';
    }

    /** Apply a single server-side change, then replace stale values (including switches after failure). */
    async change(request) {
        let reply = await llmaUserAction(() => llmaRequest('LLMAssistantSaveSchedule', request), translate('Could not update tasks'));
        await this.load();
        return reply;
    }

    /** Refresh run controls when a task starts, waits or finishes, without disturbing an open editor. */
    async pollRuns() {
        let list = document.getElementById('llma-schedules-list');
        if (this.pollingRuns || this.editorOpen || !list?.getClientRects().length || list.querySelector('details[open]')) {
            return;
        }
        this.pollingRuns = true;
        let revision = this.revision;
        try {
            let reply = await llmaRequest('LLMAssistantGetSchedules', {});
            if (!reply?.success || revision != this.revision || this.editorOpen || !list.getClientRects().length) {
                return;
            }
            if (this.renderedRunState != this.runState(reply.schedules || [])) {
                this.items = reply.schedules || [];
                this.renderList();
            }
        }
        catch (err) {
            // The next poll or a manual refresh can retry.
        }
        finally {
            this.pollingRuns = false;
        }
    }

    /** State that changes the controls and workspace-wait message on a task row. */
    runState(items) {
        return JSON.stringify(items.map(s => {
            let thread = LLMAState.threads?.find(t => t.id == s.lastThreadId);
            let waiting = s.workspaceWaitSince ? s : thread?.workspaceWait ? thread : s;
            return [s.id, s.runningSince, s.workspaceWait, s.lastThreadId, s.taskWorktreePending, s.taskScopeReviewRequired, s.taskWorktree?.branch,
                s.scopeReviewToken, llmaSessions.workspaceWaitState(waiting)];
        }));
    }

    /** Loads the list from the server and draws it. */
    async load() {
        let revision = ++this.revision;
        let list = document.getElementById('llma-schedules-list');
        let reply = null;
        let error = translate('You do not have permission to use schedules.');
        if (permissions.hasPermission('llm_schedules')) {
            try {
                reply = await llmaRequest('LLMAssistantGetSchedules', {});
                error = reply?.error || translate('Could not load tasks.');
            }
            catch (err) {
                error = llmaShortError(err) || translate('Could not load tasks.');
            }
        }
        if (revision != this.revision) {
            return;
        }
        let allowed = !!reply?.success;
        document.getElementById('llma-task-controls').hidden = !allowed;
        document.getElementById('llma-task-chat-settings').hidden = !allowed || !permissions.hasPermission('llm_tool_schedules');
        if (!allowed) {
            document.getElementById('llma-task-paused').hidden = true;
            if (list) {
                list.textContent = error;
            }
            this.pendingId = null;
            return;
        }
        this.data = reply;
        this.unread.clear();
        document.getElementById('llma-task-pause').textContent = reply.paused ? translate('Resume all') : translate('Pause all');
        document.getElementById('llma-task-paused').hidden = !reply.paused;
        document.getElementById('llma-task-auto').checked = !!reply.autoActivate;
        this.items = reply.schedules || [];
        this.linked = new Set(this.items.filter(s => s.task?.threadId && (s.task.mode == 'linked' || s.task.triggers?.some(t => t.kind == 'idle'))).map(s => s.task.threadId));
        this.showCount(this.items.filter(s => s.pendingAction).length);
        this.toolChoices = reply.toolChoices || [];
        this.max = reply.max || 20;
        this.renderList();
        let add = document.getElementById('llma-schedules-add');
        add.style.display = this.editorOpen ? 'none' : '';
        add.disabled = this.items.length >= this.max;
        document.getElementById('llma-task-template').disabled = add.disabled;
        if (this.pendingId) {
            let schedule = this.items.find(s => s.id == this.pendingId);
            this.pendingId = null;
            if (schedule) {
                this.openEditor(schedule);
            }
            else {
                llmaShowToast(translate('This task is no longer available.'), 'error');
            }
        }
    }

    /** A time the way the user reads it, in their own zone. */
    when(iso) {
        let date = new Date(iso);
        return isNaN(date) ? '' : date.toLocaleString([], { dateStyle: 'medium', timeStyle: 'short' });
    }

    /** Draws the list. */
    renderList() {
        let list = document.getElementById('llma-schedules-list');
        if (!list) {
            return;
        }
        this.renderedRunState = this.runState(this.items);
        let filter = document.getElementById('llma-task-filter').value;
        let items = this.items.filter(s => filter == 'all' || (filter == 'active' && s.enabled) || (filter == 'paused' && !s.enabled)
            || (filter == 'approval' && (s.pendingAction || s.lastStatus == 'awaiting_approval')) || (filter == 'history' && s.history?.length));
        if (!items.length) {
            list.innerHTML = `<div class="py-3">${this.items.length ? translate('No matching tasks.') : translate('No schedules yet. Create a task or choose a template to get started.')}</div>`;
            return;
        }
        let html = '<ul class="list-group mb-2">';
        for (let s of items) {
            let id = escapeHtml(s.id);
            let fromAssistant = s.source == 'assistant';
            let chats = [...new Set([s.createdBy, s.task?.threadId].filter(Boolean))];
            let runThread = LLMAState.threads?.find(t => t.id == s.lastThreadId);
            let waiting = s.workspaceWait || runThread?.workspaceWait;
            let waitInfo = s.workspaceWaitSince ? s : runThread || s;
            let status = s.lastStatus ? `<span class="ms-1">${llmaSessions.dotHtml(s.lastStatus)} ${escapeHtml(waiting ? translate('Waiting') : llmaSessions.label(s.lastStatus))}</span>` : '';
            let recent = s.history?.[0];
            let summary = recent ? [recent.status, recent.reason == s.lastSkipped ? null : recent.reason].filter(Boolean).join(' · ') : translate('No activity');
            let next = s.enabled && s.nextRunAt ? `${translate('Next')}: ${escapeHtml(this.when(s.nextRunAt))}` : (s.enabled ? '' : translate('Off'));
            let last = s.lastRunAt ? `${translate('Last')}: ${escapeHtml(this.when(s.lastRunAt))}${status}` : translate('Never run');
            html += `<li class="list-group-item bg-transparent" data-schedule-id="${id}">`
                + `<div class="d-flex flex-wrap align-items-center gap-2">`
                + `<div class="form-check form-switch m-0"><input class="form-check-input llma-schedule-switch" type="checkbox" role="switch" ${s.enabled ? 'checked' : ''} ${s.taskWorktreePending || s.taskScopeReviewRequired ? 'disabled' : ''} aria-label="${escapeHtml(translate('On'))}"></div>`
                + `<span class="llma-schedule-text text-break"><b>${escapeHtml(s.title)}</b>`
                + (fromAssistant ? ` <span class="badge text-bg-warning">${translate('From the assistant')}</span>` : '')
                + ` <span class="badge text-bg-secondary">${escapeHtml(s.triggerText || '')}</span>`
                + (s.taskWorktree ? ` <span class="badge text-bg-secondary">${translate('Task worktree')}</span>` : s.scopeHasWorktrees ? ` <span class="badge text-bg-secondary">${translate('Shared worktree')}</span>` : '')
                + (s.taskWorktreePending ? ` <span class="badge text-bg-warning">${translate('Isolation review needed')}</span>` : '')
                + (s.taskScopeReviewRequired ? ` <span class="badge text-bg-warning">${translate('Workspace review needed')}</span>` : '')
                + (s.taskWorktree?.branch ? ` <small>${escapeHtml(s.taskWorktree.branch)}</small>` : '')
                + `<br><small class="text-muted">${next}${next ? ' · ' : ''}${last}${s.runCount ? ` · ${s.runCount} ${translate('runs')}` : ''}</small>`
                + (s.lastSkipped ? `<br><small class="text-warning">${escapeHtml(translate('Skipped'))}: ${escapeHtml(s.lastSkipped)}</small>` : '')
                + (s.scopeReviewError && s.scopeReviewError != s.lastSkipped ? `<br><small class="text-warning">${escapeHtml(s.scopeReviewError)}</small>` : '')
                + (waiting ? `<br><small>${escapeHtml(translate('Waiting for the shared workspace.'))} ${escapeHtml(llmaSessions.workspaceWaitText(waitInfo, this.items))}</small>` : '')
                + `</span>`
                + `<span class="d-flex flex-wrap gap-2 ms-auto">`
                + `<button type="button" class="basic-button llma-schedule-run" ${this.data.paused || s.taskWorktreePending || s.taskScopeReviewRequired ? 'disabled' : ''}>${translate('Run now')}</button>`
                + (s.runningSince ? `<button type="button" class="basic-button llma-schedule-stop">${translate('Stop run')}</button>` : '')
                + (s.scopeReviewToken ? `<button type="button" class="basic-button llma-schedule-review-scope">${translate('Review folders')}</button>` : '')
                + (s.taskWorktreePending ? `<button type="button" class="basic-button llma-schedule-resume-isolation">${translate('Resume review')}</button>` : '')
                + chats.map(chat => {
                    let name = this.data.threads?.find(t => t.id == chat)?.title || translate('Unavailable chat');
                    let label = chats.length > 1 ? `${translate(chat == s.createdBy ? 'Unlink creator' : 'Unlink conversation')}: ${name}` : translate('Unlink chat');
                    return `<button type="button" class="basic-button llma-schedule-unlink" data-chat-id="${escapeHtml(chat)}" title="${escapeHtml(name)}">${escapeHtml(label)}</button>`;
                }).join('')
                + `<button type="button" class="basic-button llma-schedule-edit">${translate('Edit')}</button>`
                + `<details class="llma-schedule-more"><summary class="basic-button">${translate('More')}</summary><div>`
                + (s.canCreateTaskWorktree && !s.taskWorktreePending ? `<button type="button" class="basic-button llma-schedule-isolate">${translate('Isolate repository')}</button>` : '')
                + (s.taskWorktreePending ? `<button type="button" class="basic-button llma-schedule-use-shared">${translate('Use shared repository')}</button>` : '')
                + (s.taskWorktreePending ? `<button type="button" class="basic-button llma-schedule-cancel-isolation">${translate('Cancel isolation setup')}</button>` : '')
                + (s.taskWorktree ? `<button type="button" class="basic-button llma-schedule-inspect-tree">${translate('Inspect task worktree')}</button>` : '')
                + (s.threadId ? `<button type="button" class="basic-button llma-schedule-open">${translate('Open')}</button>` : '')
                + (s.lastThreadId && s.lastThreadId != s.threadId ? `<button type="button" class="basic-button llma-schedule-open-run">${translate('Open latest run')}</button>` : '')
                + `<button type="button" class="basic-button llma-schedule-delete">${translate('Delete')}</button></div></details>`
                + `</span></div>`
                + (s.pendingAction ? `<div class="llma-task-row mt-2"><span>${escapeHtml(s.pendingAction.text)}</span>
                    <button type="button" class="basic-button llma-task-approve">${translate('Approve')}</button>
                    <button type="button" class="basic-button llma-task-deny">${translate('Deny')}</button></div>` : '')
                + (s.history?.length || s.task ? `<details class="llma-task-history mt-2" ${filter == 'history' ? 'open' : ''}>
                    <summary>${translate('History and state')} · ${escapeHtml(summary)}</summary></details>` : '')
                + '</li>';
        }
        html += '</ul>';
        list.innerHTML = html;
        for (let row of list.querySelectorAll('li')) {
            let s = this.items.find(i => i.id == row.dataset.scheduleId);
            row.querySelector('.llma-schedule-switch').addEventListener('change', (e) => this.setEnabled(s, e.target.checked));
            row.querySelector('.llma-schedule-run').addEventListener('click', () => this.runNow(s));
            row.querySelector('.llma-schedule-stop')?.addEventListener('click', () => this.change({ scheduleId: s.id, stopRun: true }));
            row.querySelector('.llma-schedule-review-scope')?.addEventListener('click', () => this.reviewScope(s));
            row.querySelector('.llma-schedule-open')?.addEventListener('click', () => this.open(s));
            row.querySelector('.llma-schedule-open-run')?.addEventListener('click', () => {
                document.getElementById('llma-settings-close')?.click();
                llmaSwitchThread(s.lastThreadId);
            });
            for (let button of row.querySelectorAll('.llma-schedule-unlink')) {
                button.addEventListener('click', () => this.unlink(s, button.dataset.chatId));
            }
            row.querySelector('.llma-schedule-edit').addEventListener('click', () => this.openEditor(s));
            row.querySelector('.llma-schedule-isolate')?.addEventListener('click', () => this.isolateRepository(s));
            row.querySelector('.llma-schedule-inspect-tree')?.addEventListener('click', () => this.isolateRepository(s, true));
            row.querySelector('.llma-schedule-resume-isolation')?.addEventListener('click', () => this.resumeIsolation(s));
            row.querySelector('.llma-schedule-use-shared')?.addEventListener('click', () => this.resumeIsolation(s, true));
            row.querySelector('.llma-schedule-cancel-isolation')?.addEventListener('click', () => this.cancelIsolation(s));
            row.querySelector('.llma-schedule-delete').addEventListener('click', () => this.remove(s));
            row.querySelector('.llma-task-history')?.addEventListener('toggle', e => {
                if (e.currentTarget.open) {
                    this.activity(e.currentTarget, s);
                }
            });
            for (let approve of [true, false]) {
                row.querySelector(approve ? '.llma-task-approve' : '.llma-task-deny')?.addEventListener('click', () =>
                    this.change({ scheduleId: s.id, approvalId: s.pendingAction.id, approve }));
            }
        }
    }

    /** Build details on demand. Values are never interpreted as markup. */
    activity(details, s) {
        if (details.childElementCount > 1) {
            return;
        }
        if (s.history?.length) {
            let note = createDiv(null, 'small text-muted mt-2');
            note.textContent = translate('A run can have several history entries.');
            details.appendChild(note);
        }
        for (let entry of s.history || []) {
            let item = createDiv(null, 'llma-task-row my-2');
            let status = entry.status == 'running' ? translate('Started') : entry.status;
            item.textContent = [this.when(entry.at), status, entry.branch >= 0 && entry.branch != null ? translate('Branch') + ' ' + (entry.branch + 1) : '', entry.reason].filter(Boolean).join(' · ');
            if (entry.threadId) {
                let button = document.createElement('button');
                button.className = 'basic-button';
                button.type = 'button';
                button.textContent = translate('Open');
                button.addEventListener('click', () => this.open(entry));
                item.appendChild(button);
            }
            details.appendChild(item);
        }
        if (s.task) {
            let state = document.createElement('pre');
            state.textContent = JSON.stringify(s.state || {}, null, 2);
            let edit = createDiv(null, 'llma-task-row');
            edit.innerHTML = `<input class="form-control form-control-sm" placeholder="${translate('Key')}" aria-label="${translate('Task state key')}">
                <input class="form-control form-control-sm" placeholder="${translate('Value')}" aria-label="${translate('Task state value')}">
                <button type="button" class="basic-button">${translate('Set variable')}</button>`;
            let [key, value] = edit.querySelectorAll('input');
            edit.querySelector('button').addEventListener('click', () =>
                this.change({ scheduleId: s.id, stateKey: key.value.trim(), stateValue: LLMATaskEditor.scalar(value.value) }));
            details.append(state, edit);
        }
    }

    /** Turns a schedule on or off, keeping everything else about it. */
    async setEnabled(schedule, enabled) {
        return this.change({ scheduleId: schedule.id, enabled });
    }

    /** Confirm the precise folders before binding a task's workspace. */
    async reviewScope(schedule) {
        let folders = (schedule.scopeReviewFolders || []).join('\n');
        let shared = schedule.scopeSharedWorktrees ? '\n\n' + translate('Runs share the worktree with the source chat and its agents. They do not get a fresh copy.') : '';
        if (!confirm(translate('Allow this task to use these current folders?') + '\n\n' + folders + shared)) return false;
        let reply = await this.change({ scheduleId: schedule.id, confirmWorkspaceScope: schedule.scopeReviewToken });
        return !!reply?.success;
    }

    /** A cancelled isolation setup stays paused until the user explicitly resolves it. */
    async resumeIsolation(schedule, shared = false) {
        let current = schedule;
        if (current.scopeReviewToken) {
            if (!await this.reviewScope(current)) return;
            current = this.items.find(item => item.id == schedule.id);
        }
        if (!current || (shared ? !current.pendingScopeToken || !current.pendingScopeFolders?.length : !current.canCreateTaskWorktree)) {
            llmaShowToast(translate('Review this task’s project folders before continuing.'), 'error');
            return;
        }
        await this.isolateRepository(current, false, shared);
    }

    /** Discard only the pending choice; files and task history stay in place. */
    async cancelIsolation(schedule) {
        if (!confirm(translate('Cancel isolation setup? The task will stay off. Its workspace must be reviewed before it can run. No files or history will be removed.'))) return;
        let reply = await this.change({ scheduleId: schedule.id, cancelPendingIsolation: true });
        if (reply?.success) llmaShowToast(translate('Isolation setup cancelled. Review the workspace before running this task.'), 'info');
    }

    /** Removes one chat association while keeping the task and its worktree. */
    async unlink(schedule, chatId) {
        let name = this.data.threads?.find(t => t.id == chatId)?.title || translate('this chat');
        let message = `${translate('Unlink')} "${name}" ${translate('from')} "${schedule.title}"?\n\n`
            + translate('The task will be paused for review. Its history and folders will be kept. If this is its linked conversation, future runs will start independently.');
        if (!confirm(message)) {
            return;
        }
        let reply = await this.change({ scheduleId: schedule.id, unlinkChat: chatId });
        if (reply?.success) {
            llmaShowToast(translate('Chat unlinked from task.'), 'info');
        }
    }

    /** Review exactly which repository is isolated before creating its persistent task worktree. */
    async isolateRepository(schedule, inspect = false, shared = false) {
        if (document.querySelector('.llma-task-isolate-dialog')) return;
        let dialog = document.createElement('dialog');
        dialog.className = 'llma-folder-dialog llma-task-isolate-dialog';
        dialog.innerHTML = `<form class="llma-worktree-manager"><header class="llma-worktree-header">
            <div><h5>${escapeHtml(translate(inspect ? 'Task worktree' : shared ? 'Use shared repository' : 'Isolate repository'))}</h5><p>${escapeHtml(schedule.title)}</p></div>
            <button class="llma-worktree-close" type="button" aria-label="${escapeHtml(translate('Close'))}">×</button></header>
            <div class="llma-task-isolate-review" aria-live="polite">${escapeHtml(translate('Checking the repository…'))}</div>
            <div role="alert" class="llma-worktree-error"></div>
            <footer class="llma-worktree-footer"><button class="basic-button llma-task-isolate-cancel" type="button">${escapeHtml(translate('Cancel'))}</button>
            ${inspect ? '' : `<button class="basic-button btn-primary llma-task-isolate-confirm" type="submit" disabled>${escapeHtml(translate(shared ? 'Use shared repository' : 'Create task worktree'))}</button>`}</footer></form>`;
        document.body.appendChild(dialog);
        let form = dialog.querySelector('form');
        let review = form.querySelector('.llma-task-isolate-review');
        let error = form.querySelector('[role=alert]');
        let submit = form.querySelector('[type=submit]');
        let creating = false;
        let close = () => dialog.close();
        form.querySelector('.llma-worktree-close').addEventListener('click', close);
        form.querySelector('.llma-task-isolate-cancel').addEventListener('click', close);
        dialog.addEventListener('close', () => dialog.remove());
        dialog.addEventListener('cancel', e => { if (creating) e.preventDefault(); });
        dialog.showModal();
        let preview;
        try {
            preview = shared ? { success: true, scopeToken: schedule.pendingScopeToken, sharedFolders: schedule.pendingScopeFolders }
                : await llmaRequest('LLMAssistantPreviewTaskWorktree', { scheduleId: schedule.id });
            if (!preview?.success) throw new Error(preview?.error || translate('Could not inspect this repository.'));
            if (!dialog.isConnected) return;
            review.replaceChildren();
            let facts = document.createElement('dl');
            facts.className = 'llma-task-isolate-facts';
            review.appendChild(facts);
            let add = (label, value) => {
                let row = document.createElement('div');
                let heading = document.createElement('dt');
                let content = document.createElement('dd');
                heading.textContent = translate(label);
                content.textContent = value || translate('Unavailable');
                row.append(heading, content);
                facts.appendChild(row);
            };
            if (shared) add('Shared folders', preview.sharedFolders.join('\n'));
            else {
                add('Selected checkout', preview.checkoutPath);
                if (inspect) add('Branch', schedule.taskWorktree?.branch);
                if (preview.sourcePath && preview.sourcePath != preview.checkoutPath) add('Original repository', preview.sourcePath);
                add('Starting commit', preview.baseCommit?.slice(0, 12));
                add('Uncommitted changes', preview.dirty === true ? translate(inspect ? 'Present' : 'Present — these changes will not be copied.')
                    : preview.dirty === false ? translate('None detected') : translate('Could not determine'));
                if (preview.sharedFolders?.length) add('Other shared project folders', preview.sharedFolders.join('\n'));
            }
            let note = document.createElement('p');
            note.className = 'llma-task-isolate-note';
            note.textContent = translate(inspect ? 'This task has its own worktree for this repository. Other project folders remain shared.' : shared
                ? 'The task will use these shared folders, including uncommitted changes. It will stay off until you enable it.'
                : 'A new branch and folder start from this commit. Only this repository is isolated; other project folders stay shared. Git may run repository hooks. The task will be paused until you review and enable it.');
            review.appendChild(note);
            if (submit) submit.disabled = false;
        }
        catch (ex) {
            if (!dialog.isConnected) return;
            review.textContent = '';
            error.textContent = llmaShortError(ex) || translate('Could not inspect this repository.');
        }
        form.addEventListener('submit', async e => {
            e.preventDefault();
            if (!preview || !submit || submit.disabled) return;
            creating = true;
            submit.disabled = true;
            form.querySelector('.llma-worktree-close').disabled = true;
            form.querySelector('.llma-task-isolate-cancel').disabled = true;
            error.textContent = '';
            try {
                let result = shared ? await llmaRequest('LLMAssistantSaveSchedule', { scheduleId: schedule.id, confirmSharedWorkspace: preview.scopeToken })
                    : await llmaRequest('LLMAssistantCreateTaskWorktree', { scheduleId: schedule.id, scopeToken: preview.scopeToken,
                        revisionToken: preview.revisionToken, baseCommit: preview.baseCommit });
                if (!result?.success) throw new Error(result?.error || translate(shared ? 'Could not use the shared repository.' : 'Could not create the task worktree.'));
                dialog.close();
                await this.load();
                llmaShowToast(translate(shared ? 'Shared repository selected. Review the task before enabling it.' : 'Task worktree created. Review the task before enabling it.'), 'success');
            }
            catch (ex) {
                creating = false;
                error.textContent = llmaShortError(ex) || translate('Could not create the task worktree.');
                form.querySelector('.llma-worktree-close').disabled = false;
                form.querySelector('.llma-task-isolate-cancel').disabled = false;
            }
        });
    }

    /** Starts a run now. */
    async runNow(schedule) {
        let reply = await llmaUserAction(() => llmaRequest('LLMAssistantRunSchedule', { scheduleId: schedule.id }), translate('Could not start the run'));
        if (reply) {
            llmaShowToast(reply.started ? translate('Started a run.') : `${translate('Did not run')}: ${reply.reason}`, reply.started ? 'info' : 'error');
            await this.load();
            if (typeof llmaLoadThreads == 'function') {
                await llmaLoadThreads();
            }
        }
    }

    /** Closes the settings and opens the chat the schedule's runs are listed under. */
    open(schedule) {
        document.getElementById('llma-settings-close')?.click();
        llmaSwitchThread(schedule.lastStatus == 'awaiting_approval' ? schedule.lastThreadId : schedule.threadId);
    }

    /** Deletes a schedule (its chat and runs stay). */
    async remove(schedule) {
        if (!confirm(`${translate('Delete')} "${schedule.title}"?`)) {
            return;
        }
        let reply = await llmaUserAction(() => llmaRequest('LLMAssistantDeleteSchedule', { scheduleId: schedule.id }), translate('Could not delete'));
        if (reply) {
            if (this.editing && this.editing.id == schedule.id) {
                this.closeEditor();
            }
            await this.load();
        }
    }

    /** Which kind of "when" a stored trigger is in the editor: every, daily, weekly, cron or once. */
    kindOf(schedule) {
        let trigger = schedule.trigger || {};
        if (trigger.kind == 'every') {
            return 'every';
        }
        if (trigger.kind == 'at') {
            return 'once';
        }
        if (/^\d+ \d+ \* \* \*$/.test(trigger.cron || '')) {
            return 'daily';
        }
        return /^\d+ \d+ \* \* [0-6]$/.test(trigger.cron || '') ? 'weekly' : 'cron';
    }

    /** "09:30" from a daily or weekly cron expression. */
    timeOf(cron) {
        let parts = (cron || '').split(' ');
        return `${String(parts[1] ?? '9').padStart(2, '0')}:${String(parts[0] ?? '0').padStart(2, '0')}`;
    }

    /** A date and time as the text the "Date and time" box takes: YYYY-MM-DD HH:MM in the browser's own zone. */
    localInputValue(iso) {
        let date = new Date(iso);
        if (isNaN(date)) {
            return '';
        }
        let pad = n => String(n).padStart(2, '0');
        return `${date.getFullYear()}-${pad(date.getMonth() + 1)}-${pad(date.getDate())} ${pad(date.getHours())}:${pad(date.getMinutes())}`;
    }

    /** Opens the editor on a schedule, or on a new one when none is given. */
    openEditor(schedule = null, template = {}) {
        let zone = 'UTC';
        try {
            zone = Intl.DateTimeFormat().resolvedOptions().timeZone || 'UTC';
        }
        catch {
            zone = 'UTC';
        }
        let value = {
            title: '', prompt: '', trigger: { kind: 'every', everyMinutes: 60 }, timezone: zone, approvalMode: 'ask', model: '', enabled: true,
            toolIds: [],
            ...template,
        };
        if (schedule) {
            value = { ...value, ...schedule };
        }
        this.editing = schedule ? { ...schedule } : null;
        this.editorOpen = true;
        let kind = LLMATaskEditor.requiresAdvanced(value.task) ? 'advanced' : this.kindOf(value);
        let trigger = value.trigger || {};
        let weekday = kind == 'weekly' ? (trigger.cron || '').split(' ')[4] : '1';
        let models = LLMAState.availableModels || [];
        let forms = new LLMASettingsForms();
        let assistants = this.data.assistants || LLMAState.assistants;
        if (value.model && !models.some(m => m.id == value.model)) {
            models = [...models, { id: value.model }];
        }
        if (value.assistantId && !assistants.some(a => a.id == value.assistantId)) {
            assistants = [...assistants, { id: value.assistantId }];
        }
        let kinds = ['every', 'daily', 'weekly', 'cron', 'once', 'advanced'];
        let html = forms.group('llma_sched_main', schedule ? translate('Edit task') : translate('New task'), translate('Choose Advanced for conditions, multiple triggers and ongoing conversations.'), [
            forms.text('llma-sched-title', 'Name', 'A short name, shown in the chat list.', value.title, 'normal'),
            forms.text('llma-sched-prompt', 'Prompt', 'Default instructions for an assistant run. Optional for branches that supply their own actions.', value.prompt || '', 'big'),
            forms.dropdown('llma-sched-kind', 'When', 'How often it runs.', kinds, kind, ['Every so many minutes', 'Every day at a time', 'Every week on a day', 'A cron expression', 'Once', 'Advanced · triggers and rules']),
            forms.number('llma-sched-every', 'Every (minutes)', 'At least 5. For example 60 for every hour, 1440 for every day.', trigger.everyMinutes || 60, 5, 43200, 1),
            forms.text('llma-sched-time', 'At', 'The time of day, as HH:MM (24 hours), in the time zone below.', kind == 'daily' || kind == 'weekly' ? this.timeOf(trigger.cron) : '09:00', 'normal'),
            forms.dropdown('llma-sched-weekday', 'On', 'The day of the week.', ['1', '2', '3', '4', '5', '6', '0'], weekday, ['Monday', 'Tuesday', 'Wednesday', 'Thursday', 'Friday', 'Saturday', 'Sunday']),
            forms.text('llma-sched-cron', 'Cron expression', 'Five fields: minute hour day-of-month month day-of-week, for example 0 9 * * 1-5 for 9:00 on weekdays. Runs must be at least 5 minutes apart.', kind == 'cron' ? trigger.cron : '0 9 * * 1-5', 'normal'),
            forms.text('llma-sched-once', 'Date and time', 'When it runs, once, as YYYY-MM-DD HH:MM in this browser\'s time zone, for example 2026-12-01 09:00.', kind == 'once' ? this.localInputValue(trigger.at) : '', 'normal'),
            forms.text('llma-sched-zone', 'Time zone', 'The time zone the time and cron are read in, for example Europe/Paris.', value.timezone, 'normal'),
        ]) + '<div id="llma-task-advanced"></div>' + forms.group('llma_sched_run', translate('How a run works'), translate('Select the assistant and the tools this task is allowed to use.'), [
            forms.dropdown('llma-sched-assistant', 'Assistant', 'The assistant for this task.', ['', ...assistants.map(a => a.id)], value.assistantId || '', [translate('Active assistant'), ...assistants.map(a => a.name || a.id)]),
            forms.dropdown('llma-sched-approval', 'Approvals', 'Ask waits for you before anything that changes something (and is refused if you do not answer in time). Plan lets it only read. Auto lets it do everything without asking.', ['ask', 'plan', 'auto'], value.approvalMode, ['Ask before changes', 'Read only (plan)', 'Do everything (auto)']),
            forms.dropdown('llma-sched-model', 'Model', 'The model each run uses.', ['', ...models.map(m => m.id)], value.model || '', [translate('My default model'), ...models.map(m => m.name || m.id)]),
            forms.checkbox('llma-sched-enabled', 'On', 'A schedule that is off does not run.', value.enabled),
        ]) + '<div id="llma-task-tools"></div>'
            + `<div class="d-flex flex-wrap gap-2 mt-2 align-items-center"><button type="button" class="basic-button btn-primary" id="llma-sched-save">${translate('Save')}</button>`
            + `<button type="button" class="basic-button" id="llma-sched-cancel">${translate('Cancel')}</button>`
            + `<button type="button" class="basic-button" id="llma-sched-preview">${translate('Show the next runs')}</button></div>`
            + '<div id="llma-sched-preview-out" role="status" class="small mt-2"></div>';
        if (schedule?.task && schedule.source == 'assistant' && !schedule.managedByUser) {
            html = `<div class="llma-settings-note mb-2">${translate('Editing this task’s instructions, triggers, tools or context transfers control from its chat to you. Switching it on or off preserves chat access.')}</div>` + html;
        }
        let editor = document.getElementById('llma-schedules-editor');
        document.getElementById('llma-task-browser').hidden = true;
        editor.innerHTML = html;
        editor.style.display = '';
        if (llmaModelPages.paged) {
            llmaInitModelSelect2(document.getElementById('llma-sched-model'));
        }
        this.advanced = new LLMATaskEditor(this, value);
        let picker = document.getElementById('llma-sched-kind');
        picker.disabled = kind == 'advanced';
        picker.addEventListener('change', () => {
            if (picker.value == 'advanced' && !this.advanced.initialized) {
                picker.value = kind;
                this.advanced.task.triggers = [this.buildTrigger() || { kind: 'every', everyMinutes: 60 }];
                picker.value = 'advanced';
            }
            kind = picker.value;
            this.updateVisibility();
        });
        document.getElementById('llma-sched-assistant').addEventListener('change', () => this.advanced.drawTools());
        document.getElementById('llma-sched-save').addEventListener('click', () => this.save());
        document.getElementById('llma-sched-cancel').addEventListener('click', () => this.closeEditor());
        document.getElementById('llma-sched-preview').addEventListener('click', () => this.preview());
        document.getElementById('llma-schedules-add').style.display = 'none';
        this.updateVisibility();
        // Compare the form with its initial values. Controls can reorder tool IDs, round a date to
        // the minute or normalize time zones. None of those should take ownership away from a chat.
        this.originalDraft = schedule ? JSON.stringify({ ...this.definition(), enabled: undefined }) : null;
        editor.scrollIntoView({ block: 'start' });
    }

    /** Shows the fields that apply to the chosen kind of "when". */
    updateVisibility() {
        let kind = document.getElementById('llma-sched-kind').value;
        let show = (id, visible) => {
            let box = findParentOfClass(document.getElementById(id), 'auto-input');
            if (box) {
                box.style.display = visible ? '' : 'none';
            }
        };
        show('llma-sched-every', kind == 'every');
        show('llma-sched-time', kind == 'daily' || kind == 'weekly');
        show('llma-sched-weekday', kind == 'weekly');
        show('llma-sched-cron', kind == 'cron');
        show('llma-sched-once', kind == 'once');
        show('llma-sched-zone', kind != 'every' && kind != 'once');
        this.advanced.show(kind == 'advanced');
    }

    /** The trigger the editor describes, in the server's form, or null (with a toast) when it is not complete. */
    buildTrigger() {
        let get = id => document.getElementById(id).value.trim();
        let kind = get('llma-sched-kind');
        if (kind == 'every') {
            return { kind: 'every', everyMinutes: parseInt(get('llma-sched-every')) };
        }
        if (kind == 'cron') {
            return { kind: 'cron', cron: get('llma-sched-cron') };
        }
        if (kind == 'once') {
            let date = new Date(get('llma-sched-once').replace(' ', 'T'));
            if (isNaN(date)) {
                llmaShowToast(translate('Pick a date and time.'), 'error');
                return null;
            }
            return { kind: 'at', at: date.toISOString() };
        }
        let time = get('llma-sched-time').match(/^(\d{1,2}):(\d{2})$/);
        if (!time || parseInt(time[1]) > 23 || parseInt(time[2]) > 59) {
            llmaShowToast(translate('Write the time as HH:MM, for example 09:30.'), 'error');
            return null;
        }
        let day = kind == 'weekly' ? get('llma-sched-weekday') : '*';
        return { kind: 'cron', cron: `${parseInt(time[2])} ${parseInt(time[1])} * * ${day}` };
    }

    /** The zone the trigger is read in: the one in the box for cron, and UTC for "every" and "once", which are instants. */
    zoneFor(trigger) {
        return trigger.kind == 'cron' ? document.getElementById('llma-sched-zone').value.trim() : 'UTC';
    }

    /** Shows when the trigger in the editor would run next. */
    async preview() {
        if (this.advanced.visible) {
            await this.advanced.preview();
            return;
        }
        let trigger = this.buildTrigger();
        let out = document.getElementById('llma-sched-preview-out');
        if (!trigger) {
            return;
        }
        let reply = null;
        try {
            reply = await llmaRequest('LLMAssistantPreviewSchedule', { trigger: trigger, timezone: this.zoneFor(trigger), count: 5 });
        }
        catch (err) {
            // The server says why a trigger is not allowed (too often, an unknown zone, ...).
            out.textContent = llmaShortError(err) || translate('That is not a valid schedule.');
            return;
        }
        out.textContent = reply.times.length ? `${translate('Next runs')}: ${reply.times.map(t => this.when(t.utc)).join(' · ')}` : translate('It never runs.');
    }

    /** The same definition is sent for preview and save. */
    definition() {
        let get = id => document.getElementById(id);
        let task = this.advanced.visible ? this.advanced.definition() : undefined;
        let trigger = task ? task.triggers[0] : this.buildTrigger();
        if (!trigger) {
            return;
        }
        // New timer tasks use the same history and limits as more complex rules. A legacy schedule stays
        // in its original format until the user explicitly switches to advanced controls.
        if (!task && (!this.editing || this.editing.task)) {
            task = { mode: 'independent', triggers: [trigger] };
        }
        let schedule = {
            title: get('llma-sched-title').value.trim(),
            prompt: get('llma-sched-prompt').value,
            trigger: trigger,
            task,
            timezone: this.advanced.visible ? get('llma-sched-zone').value.trim() : this.zoneFor(trigger),
            approvalMode: get('llma-sched-approval').value,
            model: get('llma-sched-model').value,
            enabled: get('llma-sched-enabled').checked,
            assistantId: get('llma-sched-assistant').value,
            toolIds: this.advanced.selectedTools(),
        };
        if (this.editing) {
            schedule.id = this.editing.id;
        }
        return schedule;
    }

    /** Saves the task, keeping the user's edits and showing errors inline on failure. */
    async save() {
        let button = document.getElementById('llma-sched-save');
        button.disabled = true;
        let isolate = false;
        let savedId = null;
        try {
            this.advanced.validate();
            let schedule = this.definition();
            if (!schedule) {
                return;
            }
            isolate = !this.editing && this.advanced.visible && this.advanced.canChooseIsolation() && this.advanced.isolationChoice == 'isolated';
            if (isolate) {
                schedule.enabled = false;
                schedule.requestTaskWorktree = true;
            }
            if (this.editing && JSON.stringify({ ...schedule, enabled: undefined }) == this.originalDraft) {
                if (schedule.enabled != this.editing.enabled) {
                    await llmaRequest('LLMAssistantSaveSchedule', { scheduleId: schedule.id, enabled: schedule.enabled });
                }
            }
            else {
                let reply = await llmaRequest('LLMAssistantSaveSchedule', { schedule });
                savedId = reply?.id;
            }
        }
        catch (error) {
            let out = document.getElementById('llma-sched-preview-out');
            if (button.isConnected) {
                out.textContent = llmaShortError(error) || translate('Could not save task.');
                out.scrollIntoView({ block: 'nearest' });
            }
            return;
        }
        finally {
            button.disabled = false;
        }
        if (!button.isConnected) {
            return;
        }
        this.closeEditor();
        document.getElementById('llma-task-filter').value = 'all';
        await this.load();
        if (isolate && savedId) {
            let saved = this.items.find(item => item.id == savedId);
            if (saved?.scopeReviewToken) {
                if (!await this.reviewScope(saved)) return;
                saved = this.items.find(item => item.id == savedId);
            }
            if (saved?.canCreateTaskWorktree) await this.isolateRepository(saved);
            else llmaShowToast(translate('Task saved off. Review its project folders before isolating its repository.'), 'info');
        }
    }

    /** Closes the editor. */
    closeEditor() {
        this.editing = null;
        this.originalDraft = null;
        this.advanced = null;
        this.editorOpen = false;
        document.getElementById('llma-task-browser').hidden = false;
        let editor = document.getElementById('llma-schedules-editor');
        editor.style.display = 'none';
        editor.innerHTML = '';
        let add = document.getElementById('llma-schedules-add');
        add.style.display = '';
        add.disabled = this.items.length >= this.max;
    }
}

let llmaSchedulesSettings = new LLMASchedulesSettings();

/** Wires the Schedules tab's own button. Called once when the settings dialog is set up. */
function llmaSetupSchedulesTab() {
    let add = document.getElementById('llma-schedules-add');
    if (add) {
        add.addEventListener('click', () => llmaSchedulesSettings.openEditor(null));
    }
    let manager = llmaSchedulesSettings;
    let link = document.getElementById('llma-tasks-btn');
    if (permissions.hasPermission('llm_schedules')) {
        link.hidden = false;
        link.addEventListener('click', () => manager.show());
        document.getElementById('llma-input').addEventListener('input', event => manager.typing(event));
        manager.checkNotices();
        setInterval(() => manager.checkNotices(), 30000);
    }
    document.getElementById('llma-task-filter').addEventListener('change', () => manager.renderList());
    document.getElementById('llma-task-refresh').addEventListener('click', () => manager.load());
    setInterval(() => manager.pollRuns(), 3000);
    document.getElementById('llma-task-pause').addEventListener('click', () => manager.change({ paused: !manager.data.paused }));
    document.getElementById('llma-task-auto').addEventListener('change', e => manager.change({ autoActivate: e.target.checked }));
    document.getElementById('llma-task-template').addEventListener('change', e => {
        if (e.target.value) {
            manager.openEditor(null, LLMATaskEditor.template(e.target.value, manager.data));
            e.target.value = '';
        }
    });
}
