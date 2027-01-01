/**
 * Code mode: the Chat / Code switch, the workspace picker in the composer, and the Workspace panel on the right (the workspace's files, what the
 * assistant changed with a way to undo it, a live terminal for its commands, and the chat's task list), plus the "plan ready" card.
 *
 * A chat in code mode works in a workspace folder and brings the code tools with it (see the README, "Code tools and workspaces"). The panel is built
 * from Bootstrap's nav-tabs, list-group and badge, so it carries almost no styling of its own (llma-code.css only lays out the two areas).
 */
class LLMACodeMode {

    constructor() {
        /** The mode of the chat showing (or, with no chat yet, of the next one): 'chat' or 'code'. */
        this.mode = 'chat';
        /** Unsent composer text, keyed by chat or by the mode of an unsaved draft. */
        this.drafts = new Map();
        /** Mode change intents, used to invalidate older in-flight thread reads. */
        this.modeRevisions = new Map();
        /** Workspace intents invalidate older thread reads in this browser. */
        this.workspaceRevisions = new Map();
        /** Chats whose last workspace update could not be confirmed. */
        this.workspaceUnconfirmed = new Set();
        /** The mode the chat showing has saved. It can be 'code' before the permission is known (a chat restored at start-up), so it is kept apart from <c>mode</c>. */
        this.savedMode = 'chat';
        /** Whether the user holds llm_code_mode. */
        this.canUse = false;
        /** Shared output paths mean user-prefixed workspace folders are not private. */
        this.sharedOutputWorkspaces = false;
        /** The workspaces the user may use: {id, label, userOwned}. */
        this.workspaces = [];
        /** The workspace id saved on the chat showing, or '' for the user's default. */
        this.workspaceId = '';
        this.scopeVersion = 0;
        this.workspaceChange = null;
        /** Only the last queued workspace choice may start panel reads. */
        this.workspacePickSequence = 0;
        /** The chat whose workspace change is waiting for confirmation. */
        this.workspaceChangeThread = null;
        /** Control states owned temporarily by a workspace-change lock. */
        this.workspaceControls = null;
        /** Prevent workspace changes while a new chat and its initial workspace are being created. */
        this.creatingThread = false;
        this.readVersion = 0;
        this.changeVersion = 0;
        this.treeVersion = 0;
        /** The workspace to give the next chat, picked before it existed. */
        this.pendingWorkspace = '';
        /** A project draft or the project bound to the visible chat. */
        this.pendingProject = null;
        this.project = null;
        this.worktrees = {};
        /** The chat's task list: [{content, status}]. */
        this.todos = [];
        /** The panel tab showing: 'files', 'changes', 'terminal' or 'tasks'. */
        this.tab = 'files';
        /** The files changed, as the server lists them: {path, status, added, removed, binary, large, revertable, conflict}. */
        this.changes = [];
        /** Which view the Changes tab shows: 'session' (what the assistant's file tools changed) or 'head' (everything that differs from git HEAD). */
        this.changeSource = 'session';
        /** Why the Changes tab could not list (for example: not a git repository), or null. */
        this.changesError = null;
        this.legacyJournal = null;
        /** Paths of the changes whose diff is open, and the diffs loaded for them (by path). */
        this.openDiffs = new Set();
        this.diffs = new Map();
        /** What commands printed while they ran, by tool call id: {lines: [{stream, text}]}. A reloaded chat has only each command's saved result. */
        this.live = new Map();
        /** Folder listings by path ('' is the top), as the server sent them. */
        this.listings = new Map();
        /** Paths of the folders opened in the tree. */
        this.openFolders = new Set();
        /** The file in the viewer: {path, startLine, endLine, totalLines, content, truncated}, or null. */
        this.viewing = null;
        /** Whether the viewer shows an HTML file rendered (in a sandboxed frame) instead of its text. */
        this.previewing = false;
        /** Whether the model changed something this turn, so the tree needs reloading when it ends. */
        this.dirty = false;
    }

    /** Wires the controls and finds out what the user may do. Called once when the tab is set up. */
    async setup() {
        // Core's empty status counts image backends only. Leave every other warning visible.
        let bar = document.getElementById('top_status_bar');
        let tab = document.getElementById('maintab_llmassistant');
        let model = document.getElementById('llma-model-select');
        if (bar && tab && model) {
            let refresh = () => {
                let empty = translate('No backends present. You must configure backends in the Backends section of the Server tab before you can continue.');
                bar.classList.toggle('llma-image-only-warning', tab.classList.contains('active') && !!model.value && bar.textContent.trim() == empty);
            };
            let observer = new MutationObserver(refresh);
            observer.observe(bar, { childList: true, characterData: true, subtree: true });
            observer.observe(tab, { attributes: true, attributeFilter: ['class'] });
            observer.observe(model, { childList: true, subtree: true });
            model.addEventListener('change', refresh);
            refresh();
        }
        for (let radio of document.querySelectorAll('input[name="llma-mode"]')) {
            radio.addEventListener('change', () => {
                if (radio.checked) {
                    this.setMode(radio.id == 'llma-mode-code' ? 'code' : 'chat', true);
                }
            });
        }
        document.getElementById('llma-workspace-select')?.addEventListener('change', event => this.onPickWorkspace(event.target.value));
        document.getElementById('llma-plan-accept')?.addEventListener('click', () => this.acceptPlan());
        document.getElementById('llma-plan-keep')?.addEventListener('click', () => this.hidePlanCard());
        await this.loadWorkspaces();
        let oldMode = this.mode;
        // A chat restored while the permission was still unknown: now that it is, a code chat is a code chat.
        if (this.canUse && this.savedMode == 'code' && LLMAState.activeThreadId) {
            this.mode = 'code';
            this.refreshChanges();
        }
        this.apply();
        if (oldMode != this.mode) {
            if (llmaThreadSelectMode) llmaToggleThreadSelectMode(false);
            llmaLibrary.onModeChanged();
        }
        llmaRenderThreadList(LLMAState.threads);
    }

    /** Asks the server which workspaces the user may use, and whether code mode is open to them at all. */
    async loadWorkspaces() {
        let reply = null;
        try {
            reply = await llmaRequest('LLMAssistantGetWorkspaces', {});
        }
        catch (ex) {
            reply = null;
        }
        this.canUse = !!reply?.canUseCode;
        this.sharedOutputWorkspaces = !!reply?.sharedOutputWorkspaces;
        this.canManageRoots = !!reply?.canManageRoots;
        this.workspaces = reply?.workspaces || [];
        if (typeof llmaProjects !== 'undefined') await llmaProjects.load();
    }

    /** True when the chat showing is in code mode. */
    get isCode() {
        return this.mode == 'code';
    }

    /** Whether the open chat is waiting for its workspace update. */
    get workspaceChanging() {
        return !!this.workspaceChange && !!LLMAState.activeThreadId && this.workspaceChangeThread == LLMAState.activeThreadId;
    }

    /** Whether an open chat must be reopened before its workspace can be used. */
    get workspaceBlocked() {
        return this.workspaceChanging || (!!LLMAState.activeThreadId && this.workspaceUnconfirmed.has(LLMAState.activeThreadId));
    }

    workspaceBlockMessage() {
        return this.workspaceUnconfirmed.has(LLMAState.activeThreadId)
            ? translate('Reopen this chat to confirm its workspace.') : translate('Wait for the workspace change to finish.');
    }

    /** Keep entry controls aligned with the open chat, even after navigation during an update. */
    syncWorkspaceControls() {
        let busy = this.workspaceBlocked;
        if (busy && !this.workspaceControls) {
            let input = document.getElementById('llma-input');
            let controls = ['llma-send-btn', 'llma-tools-btn', 'llma-attach-file'].map(id => document.getElementById(id)).filter(Boolean);
            let attachment = document.getElementById('llma-attach-label');
            this.workspaceControls = { input, readOnly: input?.readOnly, controls: controls.map(control => [control, control.disabled]), attachment, ariaDisabled: attachment?.getAttribute('aria-disabled') };
            if (input) input.readOnly = true;
            for (let control of controls) control.disabled = true;
            if (attachment) {
                attachment.classList.add('llma-workspace-pending');
                attachment.setAttribute('aria-disabled', 'true');
            }
        }
        else if (!busy && this.workspaceControls) {
            let saved = this.workspaceControls;
            this.workspaceControls = null;
            if (saved.input?.isConnected) saved.input.readOnly = saved.readOnly;
            for (let [control, disabled] of saved.controls) if (control.isConnected) control.disabled = disabled;
            if (saved.attachment?.isConnected) {
                saved.attachment.classList.remove('llma-workspace-pending');
                if (saved.ariaDisabled === null) saved.attachment.removeAttribute('aria-disabled');
                else saved.attachment.setAttribute('aria-disabled', saved.ariaDisabled);
            }
        }
    }

    /** A chat without an explicit mode is an ordinary chat (including older saved chats). */
    matchesMode(thread) {
        return (thread?.mode == 'code' ? 'code' : 'chat') == this.mode;
    }

    /** Remember unsaved Code text with its workspace, so another project cannot inherit it. */
    draftKey() {
        if (LLMAState.activeThreadId) return `thread:${LLMAState.activeThreadId}`;
        return this.isCode ? `draft:code:${this.pendingProject?.id || 'workspace'}:${this.pendingWorkspace || this.workspaceId || 'user:default'}` : 'draft:chat';
    }

    /** Save text before navigating. Media is global to the composer, so do not silently carry it to a different chat. */
    saveDraft() {
        if (typeof llmaAttachmentReading === 'function' && llmaAttachmentReading()) {
            llmaShowToast(translate('Wait for the attachment to finish loading.'), 'info');
            return false;
        }
        if (LLMAState.attachedImage || (!LLMAState.activeThreadId && llmaChatDocuments.hasPending())) {
            llmaShowToast(translate('Send or remove the attachment before switching chats.'), 'info');
            return false;
        }
        let input = document.getElementById('llma-input');
        if (input) {
            let key = this.draftKey();
            if (input.value) this.drafts.set(key, input.value);
            else this.drafts.delete(key);
        }
        return true;
    }

    /** Restore only the text saved for the chat or unsaved draft now showing. */
    restoreDraft() {
        let input = document.getElementById('llma-input');
        if (input) {
            let key = this.draftKey();
            input.value = this.drafts.get(key) || '';
            this.drafts.delete(key);
            input.dispatchEvent(new Event('input', { bubbles: true }));
        }
        if (typeof llmaRefreshWorkspaceRetry === 'function') llmaRefreshWorkspaceRetry();
    }

    /** Switch the view and start a draft in that mode without changing the saved mode of the chat being left. */
    async setMode(mode, persist) {
        if (LLMAState.sendPreparing) {
            llmaShowToast(translate('Wait for the current message to finish preparing before switching chats.'), 'info');
            this.apply();
            return;
        }
        if (mode == 'code' && !this.canUse) {
            llmaShowToast(translate('Code mode needs the LLM Code Mode permission.'), 'error');
            this.apply();
            return;
        }
        if (mode == this.mode) {
            this.apply();
            return;
        }
        if (LLMAState.isGenerating) {
            llmaShowToast(translate('Stop generation before switching chats'), 'info');
            this.apply();
            return;
        }
        if (!this.saveDraft()) {
            this.apply();
            return;
        }
        if (llmaThreadSelectMode) llmaToggleThreadSelectMode(false);
        this.mode = mode;
        this.savedMode = mode;
        llmaLibrary.onModeChanged();
        if (typeof llmaUpdateToolApprovalAvailability === 'function') llmaUpdateToolApprovalAvailability();
        if (mode == 'code' && LLMAState.approvalMode == 'auto') {
            // A coding session starts careful: changes and commands ask first. The user can pick Auto or Plan.
            llmaSetApprovalMode('ask', false);
        }
        let input = document.getElementById('llma-input');
        if (input) {
            input.value = '';
        }
        if (LLMAState.activeAssistantId && LLMAState.assistants.some(a => a.id == LLMAState.activeAssistantId)) {
            llmaStartChatWithAssistant(LLMAState.activeAssistantId, { persist: false, saveCurrent: false });
        }
        else {
            llmaShowWelcome({ saveCurrent: false });
        }
        // Starting a draft can restore text from an interrupted send. Keep it in addition to this mode's draft.
        let interrupted = input?.value || '';
        this.restoreDraft();
        if (input && interrupted) {
            input.value = input.value ? `${input.value}\n${interrupted}` : interrupted;
            input.dispatchEvent(new Event('input', { bubbles: true }));
        }
        this.apply();
        llmaRenderThreadList(LLMAState.threads);
        if (mode == 'code' && persist) {
            this.openPanel();
        }
    }

    /** Why a chat cannot be explicitly moved between modes, or an empty string when it can. */
    conversionError(thread, target) {
        if (!thread || !['chat', 'code'].includes(target)) return translate('Chat not found.');
        if (target == 'code' && !this.canUse) return translate('Code mode needs the LLM Code Mode permission.');
        if (thread.parentThreadId || thread.scheduleId || thread.taskRunId || LLMAState.threads.some(t => t.parentThreadId == thread.id)) {
            return translate('A chat with sessions or a scheduled run cannot be moved between modes.');
        }
        if (thread.id == LLMAState.activeThreadId && LLMAState.isGenerating) return translate('Stop generation before moving this chat.');
        if (thread.id == LLMAState.activeThreadId && this.workspaceChange) return translate('Wait for the workspace change to finish before moving this chat.');
        if (llmaSessions.isActive(thread.sessionStatus)) return translate('Stop the session before moving this chat.');
        return '';
    }

    /** Version of a chat's locally started mode changes. */
    modeRevision(threadId) {
        return this.modeRevisions.get(threadId) || 0;
    }

    /** Version of a chat's locally started workspace changes. */
    workspaceRevision(threadId) {
        return this.workspaceRevisions.get(threadId) || 0;
    }

    /** Confirm and explicitly change one saved chat's mode, leaving its approval policy and workspace unchanged. */
    async convertThread(threadId) {
        let thread = LLMAState.threads.find(t => t.id == threadId);
        let source = thread?.mode == 'code' ? 'code' : 'chat';
        let target = source == 'code' ? 'chat' : 'code';
        let reason = this.conversionError(thread, target);
        if (reason) { llmaShowToast(reason, 'info'); return; }
        if (document.querySelector('.llma-mode-dialog')) return;
        let displayedWorkspace = threadId == LLMAState.activeThreadId ? (this.workspaceId || 'user:default') : (thread.workspace || 'user:default');
        let displayedScope = threadId == LLMAState.activeThreadId ? this.scopeToken : null;
        if (threadId != LLMAState.activeThreadId) {
            let loaded = await llmaUserAction(() => llmaRequest('LLMAssistantGetThread', { threadId }), translate('Could not load the chat'));
            if (!loaded?.thread) return;
            displayedWorkspace = loaded.thread.workspace || 'user:default';
            displayedScope = loaded.thread.scopeToken || null;
        }
        let dialog = document.createElement('dialog');
        dialog.className = 'llma-folder-dialog llma-mode-dialog';
        let heading = target == 'code' ? translate('Move chat to Code?') : translate('Move chat to Chat?');
        let explanation = target == 'code'
            ? translate('Future turns in Code mode may use workspace tools. This chat keeps its existing approval setting: Auto may run changes without asking. Existing sessions and scheduled tasks may continue with their own mode and tools; stop them separately.')
            : translate('Future turns in Chat mode do not automatically receive Code mode workspace tools. This chat keeps its saved workspace and approval setting. Existing sessions and scheduled tasks may continue with their own mode and tools; stop them separately.');
        dialog.setAttribute('aria-label', heading);
        dialog.innerHTML = `<form class="d-flex flex-column gap-3"><h5>${llmaEscapeHtml(heading)}</h5>`
            + `<p>${llmaEscapeHtml(thread.title || translate('Untitled'))}</p><p>${llmaEscapeHtml(explanation)}</p>`
            + `<div role="alert" class="text-danger"></div><div class="d-flex justify-content-end gap-2">`
            + `<button class="basic-button" type="button">${translate('Cancel')}</button>`
            + `<button class="basic-button btn-primary" type="submit">${translate(target == 'code' ? 'Move to Code' : 'Move to Chat')}</button></div></form>`;
        document.body.appendChild(dialog);
        let form = dialog.querySelector('form');
        let submit = form.querySelector('[type=submit]');
        let cancel = form.querySelector('[type=button]');
        let error = form.querySelector('[role=alert]');
        cancel.onclick = () => dialog.close();
        dialog.onclose = () => dialog.remove();
        dialog.oncancel = event => { if (submit.disabled) event.preventDefault(); };
        form.onsubmit = async event => {
            event.preventDefault();
            thread = LLMAState.threads.find(t => t.id == threadId);
            reason = this.conversionError(thread, target);
            if (!reason && (thread?.mode == 'code' ? 'code' : 'chat') != source) reason = translate('This chat changed mode. Try again.');
            if (reason) { error.textContent = reason; return; }
            if (threadId == LLMAState.activeThreadId && !this.saveDraft()) return;
            let release = llmaLeafCoordinator.acquire(threadId);
            if (!release) return;
            submit.disabled = cancel.disabled = true;
            let confirmedMode = target;
            let failure = '';
            // Invalidate reads started before this intent, including when the response is lost after commit.
            this.modeRevisions.set(threadId, this.modeRevision(threadId) + 1);
            try {
                let reply = await llmaRequest('LLMAssistantSetThreadMode', { threadId, mode: target, expectedMode: source, expectedWorkspace: displayedWorkspace, expectedScope: displayedScope });
                if (!reply?.success) throw new Error(reply?.error || translate('Could not move this chat.'));
            }
            catch (ex) {
                failure = llmaShortError(ex) || translate('Could not move this chat.');
                llmaLeafCoordinator.unconfirmed.add(threadId);
                try {
                    let reply = await llmaRequest('LLMAssistantGetThread', { threadId });
                    let current = typeof reply?.thread == 'string' ? JSON.parse(reply.thread) : reply?.thread;
                    if (!current || current.id != threadId || !['chat', 'code', undefined, null, ''].includes(current.mode)) throw new Error('Chat unavailable');
                    confirmedMode = current.mode == 'code' ? 'code' : 'chat';
                    llmaLeafCoordinator.unconfirmed.delete(threadId);
                }
                catch {
                    confirmedMode = null;
                }
            }
            finally { release(); }
            if (!confirmedMode) {
                dialog.close();
                llmaShowToast(translate('Could not confirm the chat mode. Reopen this chat before continuing.'), 'error');
                return;
            }
            // Keep the index's visible mode in step until the authoritative list refresh arrives.
            let row = LLMAState.threads.find(t => t.id == threadId);
            if (row) row.mode = confirmedMode;
            let version = llmaThreadNavigationVersion;
            let wasActive = LLMAState.activeThreadId == threadId;
            // The server has changed this chat even if a later refresh fails: keep the visible mode honest immediately.
            if (wasActive && version == llmaThreadNavigationVersion && LLMAState.activeThreadId == threadId) {
                if (llmaThreadSelectMode) llmaToggleThreadSelectMode(false);
                // A mode change drops the saved scope. Do not reuse the previous mode's
                // permission while the updated thread and its folders are being fetched.
                if (confirmedMode != this.savedMode) {
                    this.invalidateWorkspace();
                    this.scopeToken = null;
                }
                this.mode = this.savedMode = confirmedMode;
                llmaLibrary.onModeChanged();
                this.apply();
                if (typeof llmaUpdateToolApprovalAvailability === 'function') llmaUpdateToolApprovalAvailability();
            }
            let organized = confirmedMode == target
                ? await llmaGroups.change({ action: 'moveChat', threadId, mode: target, groupId: null, beforeThreadId: null }, { notify: false })
                : true;
            await llmaLoadThreads();
            await llmaGroups.load();
            if (wasActive && version == llmaThreadNavigationVersion && LLMAState.activeThreadId == threadId) {
                await llmaSwitchThread(threadId);
            }
            dialog.close();
            llmaShowToast(confirmedMode != target ? failure : organized ? translate('Chat mode changed.') : translate('Chat mode changed, but its group could not be updated.'), confirmedMode != target || !organized ? 'error' : 'info');
        };
        dialog.showModal();
        cancel.focus();
    }

    /** Opens the right panel when it is collapsed (as the split bar's button does, so the choice sticks): choosing Code mode is asking to see the workspace. */
    openPanel() {
        let container = document.getElementById('llma-container');
        if (!container || !container.classList.contains('panel-collapsed') || window.innerWidth <= 1050) {
            return;
        }
        container.classList.remove('panel-collapsed');
        try {
            localStorage.setItem('llma_code_collapsed', 'false');
        }
        catch (ex) {
            // Storage can be blocked; the panel is open for this visit regardless.
        }
        let button = document.getElementById('llma-split-right-btn');
        if (button) {
            button.innerHTML = '&#x21DB;';
        }
    }

    /** Called when a chat is loaded or created: its mode, workspace and task list become what shows. */
    onThreadLoaded(thread) {
        let oldMode = this.mode;
        this.invalidateWorkspace();
        this.pendingWorkspace = '';
        this.pendingProject = null;
        this.project = thread?.projectId ? { id: thread.projectId, revision: thread.projectRevision } : null;
        this.worktrees = thread?.worktrees || {};
        this.savedMode = thread?.mode == 'code' ? 'code' : 'chat';
        this.mode = this.savedMode == 'code' && this.canUse ? 'code' : 'chat';
        if (oldMode != this.mode) {
            if (llmaThreadSelectMode) llmaToggleThreadSelectMode(false);
            llmaLibrary.onModeChanged();
        }
        this.workspaceId = thread?.workspace || '';
        this.scopeToken = thread?.scopeToken || null;
        this.detachSourceCandidate = thread?.detachSourceCandidate || null;
        this.todos = Array.isArray(thread?.todos) ? thread.todos : [];
        this.listings.clear();
        this.openFolders.clear();
        this.viewing = null;
        this.previewing = false;
        this.changes = [];
        this.changeSource = 'session';
        this.changesError = null;
        this.openDiffs.clear();
        this.diffs.clear();
        this.live.clear();
        this.hidePlanCard();
        this.apply();
        if (typeof llmaUpdateToolApprovalAvailability === 'function') llmaUpdateToolApprovalAvailability();
        if (this.isCode && !this.scopeToken && thread?.id) {
            this.bindingWorkspace = this.bindLegacyWorkspace(thread);
        }
        else if (this.isCode) {
            this.refreshChanges(thread?.id);
        }
    }

    /** Require confirmation before binding a chat to its currently available roots. */
    async bindLegacyWorkspace(thread) {
        let threadId = thread.id;
        let version = this.scopeVersion;
        let workspace = thread.workspace || 'user:default';
        this.workspaceUnconfirmed.add(threadId);
        llmaLeafCoordinator.unconfirmed.add(threadId);
        this.syncWorkspaceControls();
        if (!thread.scopeCandidate) {
            llmaShowToast(translate('This project is unavailable or has changed. Repair the project before confirming this chat.'), 'error');
            return;
        }
        let project = thread.projectId && llmaProjects.projects.find(item => item.id == thread.projectId);
        if (thread.projectId && (!project || project.revision != thread.projectRevision)) {
            llmaShowToast(translate('Load this project before confirming its folders.'), 'error');
            return;
        }
        let folders = thread.scopeCandidateFolders;
        if (!Array.isArray(folders) || !folders.length || folders.some(folder => !folder.path)) {
            llmaShowToast(translate('A project folder is unavailable. Repair it before confirming this chat.'), 'error');
            return;
        }
        let members = folders.map(folder => `${folder.workspaceId}: ${folder.path}`).join('\n');
        let message = translate('Confirm the current workspace before this Code chat can run: {0}').replace('{0}', workspace);
        message += `\n\n${translate('Authorized folders')}:\n${members}`;
        if (!confirm(message)) {
            llmaShowToast(translate('Reopen this chat to confirm its workspace before running code.'), 'info');
            return;
        }
        let reply = await llmaUserAction(() => llmaRequest('LLMAssistantBindLegacyWorkspace', { threadId, expectedWorkspace: workspace, expectedCandidateScope: thread.scopeCandidate }), translate('Could not confirm the workspace'));
        if (!reply?.success || !reply.thread?.scopeToken || LLMAState.activeThreadId != threadId || version != this.scopeVersion || !this.isCode) return;
        this.scopeToken = reply.thread.scopeToken;
        this.workspaceUnconfirmed.delete(threadId);
        llmaLeafCoordinator.unconfirmed.delete(threadId);
        this.syncWorkspaceControls();
        if (this.tab == 'files') this.renderFiles();
        this.refreshChanges(threadId);
        return true;
    }

    /** Called right after a new chat was created: the workspace picked before it existed is saved on it. */
    async onThreadCreated(thread) {
        if (thread.id != LLMAState.activeThreadId) {
            return false;
        }
        let pending = this.pendingWorkspace;
        this.onThreadLoaded(thread);
        if (this.isCode && !this.scopeToken && !await this.bindingWorkspace) return false;
        // The initial workspace is saved atomically on creation. A picker change while that
        // request was pending must still finish before the first turn uses the chat.
        if (this.isCode && pending && pending != (thread.workspace || 'user:default')) {
            this.pendingWorkspace = pending;
            return await this.ensurePendingWorkspace();
        }
        return true;
    }

    /** Retry assigning a draft's chosen workspace before any action can use the new chat. */
    async ensurePendingWorkspace() {
        if (!this.isCode || !this.pendingWorkspace || !LLMAState.activeThreadId) {
            return true;
        }
        return await this.setWorkspace(this.pendingWorkspace);
    }

    /** Before sending a Chat with explicitly enabled Code tools, confirm its exact current workspace if needed. */
    async ensureChatCodeScope(threadId, forceToolId = '') {
        this.chatCodeScopeForSend = false;
        if (this.isCode || !this.canUse || (!forceToolId && !llmaEffectiveToolsEnabled())) return true;
        let workspace = this.workspaceId || 'user:default';
        let previous = this.scopeToken || '';
        let version = this.scopeVersion;
        let preview = await llmaUserAction(() => llmaRequest('LLMAssistantPreviewChatCodeScope', { threadId, expectedWorkspace: workspace, expectedScope: previous, forceToolId }), translate('Could not check the workspace'));
        if (!preview?.success || threadId != LLMAState.activeThreadId || version != this.scopeVersion) return false;
        if (!preview.hasCodeTools) return true;
        this.chatCodeScopeForSend = true;
        if (preview.needsConfirmation) {
            let folders = preview.folders;
            if (!Array.isArray(folders) || !folders.length || folders.some(folder => !folder.path)) {
                llmaShowToast(translate('The workspace is unavailable. Review it in Code mode.'), 'error');
                return false;
            }
            let list = folders.map(folder => `${folder.workspaceId}: ${folder.path}`).join('\n');
            if (!confirm(`${translate('This assistant has Code tools enabled. Confirm the exact folders those tools may use:')}\n\n${list}`)) return false;
            let reply = await llmaUserAction(() => llmaRequest('LLMAssistantBindChatCodeScope', { threadId, expectedWorkspace: workspace,
                expectedScope: previous, expectedCandidateScope: preview.scopeCandidate }), translate('Could not confirm the workspace'));
            if (!reply?.success || !reply.scopeToken || threadId != LLMAState.activeThreadId || version != this.scopeVersion) return false;
            this.scopeToken = reply.scopeToken;
        }
        // Old change histories are otherwise only visible in the Code panel. Offer the same explicit recovery here.
        try {
            let legacy = await llmaRequest('LLMAssistantInspectLegacyJournal', { threadId, expectedWorkspace: workspace, expectedScope: this.scopeToken });
            if (threadId != LLMAState.activeThreadId || version != this.scopeVersion) return false;
            if (legacy?.available && legacy.journal) {
                this.legacyJournal = legacy.journal;
                await this.reviewLegacyJournal();
            }
        }
        catch { /* Missing or damaged history remains untouched; file tools will report it. */ }
        return threadId == LLMAState.activeThreadId && version == this.scopeVersion;
    }

    /** Carry the visible workspace into a fresh draft, where it will be saved when the first message creates the chat. */
    onNewChat() {
        this.pendingWorkspace = this.workspaceId || this.pendingWorkspace;
        this.pendingProject = this.project || this.pendingProject;
        this.project = null;
        this.worktrees = {};
        this.workspaceId = '';
        this.scopeToken = null;
        this.detachSourceCandidate = null;
        this.invalidateWorkspace();
        this.fillPicker();
        this.syncWorkspaceControls();
        this.renderPanel();
    }

    /** The mode the next chat should be created with. */
    get modeForNewChat() {
        return this.isCode ? 'code' : 'chat';
    }

    /** Shows everything that depends on the mode: the switch, the picker, the panel and the page's own marker. */
    apply() {
        let code = this.isCode;
        let codeRadio = document.getElementById('llma-mode-code');
        let chatRadio = document.getElementById('llma-mode-chat');
        if (codeRadio) {
            codeRadio.disabled = !this.canUse;
            codeRadio.checked = code;
            let label = document.querySelector('label[for="llma-mode-code"]');
            if (label) {
                label.title = this.canUse ? translate('Code mode: the chat works in a workspace and can read, change and run things in it') : translate('Code mode needs the LLM Code Mode permission');
            }
        }
        if (chatRadio) {
            chatRadio.checked = !code;
        }
        let container = document.getElementById('llma-container');
        if (container && container.classList.contains('llma-code-mode') != code) {
            container.classList.toggle('llma-code-mode', code);
            let saved = localStorage.getItem(code ? 'llma_code_collapsed' : 'llma_panel_collapsed');
            let collapsed = saved == null ? !code : saved == 'true';
            container.classList.toggle('panel-collapsed', collapsed);
            document.getElementById('llma-split-right-btn').innerHTML = collapsed ? '&#x21DA;' : '&#x21DB;';
        }
        let picker = document.getElementById('llma-workspace-select');
        if (picker) {
            picker.style.display = code ? '' : 'none';
            this.fillPicker();
        }
        this.syncWorkspaceControls();
        let label = document.querySelector('.llma-panel-header-label');
        if (label) {
            label.textContent = code ? translate('Workspace') : translate('Assistant');
        }
        if (code) {
            this.renderPanel();
        }
        else if (typeof llmaRenderAssistantPanel == 'function') {
            llmaRenderAssistantPanel(LLMAState.activeAssistantId);
        }
    }

    // ---- workspace picker -------------------------------------------------------------------------------

    /** Fills the composer's workspace dropdown. */
    fillPicker() {
        let picker = document.getElementById('llma-workspace-select');
        if (!picker) {
            return;
        }
        let current = this.workspaceId || this.pendingWorkspace || 'user:default';
        let unknown = !!LLMAState.activeThreadId && this.workspaceUnconfirmed.has(LLMAState.activeThreadId);
        let activeProject = this.project || this.pendingProject;
        let project = activeProject && llmaProjects.projects.find(item => item.id == activeProject.id);
        let choices = activeProject ? this.workspaces.filter(w => project?.members.some(member => member.workspaceId == w.id)) : this.workspaces;
        let options = choices.map(w => {
            let label = w.userOwned ? w.label : `${w.label} (${translate('shared folder')})`;
            if (this.worktrees?.[w.id]) label += ` — ${translate('worktree created on')}: ${this.worktrees[w.id].branch}`;
            return `<option value="${llmaEscapeHtml(w.id)}">${llmaEscapeHtml(label)}</option>`;
        });
        // A revoked or missing workspace must not appear to have silently changed to another one.
        if (!choices.some(w => w.id == current)) {
            options.unshift(`<option value="${llmaEscapeHtml(current)}" disabled>${llmaEscapeHtml(translate('Unavailable workspace') + ': ' + current)}</option>`);
        }
        if (unknown) options.unshift(`<option value="__unconfirmed__" disabled>${llmaEscapeHtml(translate('Workspace not confirmed — reopen chat'))}</option>`);
        if (!activeProject) options.push(`<option value="__new__">${translate('New workspace…')}</option>`);
        if (!activeProject && this.canManageRoots) {
            options.push(`<option value="__open__">${translate('Open existing folder…')}</option>`);
        }
        picker.innerHTML = options.join('');
        picker.disabled = !!this.workspaceChange || this.creatingThread || LLMAState.isGenerating || unknown;
        picker.value = unknown ? '__unconfirmed__' : current;
        picker.title = picker.selectedOptions[0]?.textContent || translate('Workspace');
    }

    /** Register a server folder with explicit consent to share it with Code users. */
    openExistingFolder({ assign = true } = {}) {
        let dialog = document.createElement('dialog');
        dialog.className = 'llma-folder-dialog';
        dialog.setAttribute('aria-labelledby', 'llma-open-title');
        dialog.innerHTML = `<form class="d-flex flex-column gap-3">
            <h5 id="llma-open-title">${translate('Open existing folder')}</h5>
            <label>${translate('Full folder path on the SwarmUI server')}
                <input class="form-control" name="path" required autocomplete="off" autofocus></label>
            <label>${translate('Workspace name')}
                <input class="form-control" name="label" required maxlength="80"></label>
            <label class="d-flex gap-2 align-items-start"><input type="checkbox" required>
                ${translate('Share this folder with all Code mode users. They may read and edit files and run permitted commands here.')}</label>
            <div role="alert" class="text-danger"></div>
            <div class="d-flex justify-content-end gap-2">
                <button class="basic-button" type="button">${translate('Cancel')}</button>
                <button class="basic-button btn-primary" type="submit">${translate('Share and open')}</button>
            </div></form>`;
        document.body.appendChild(dialog);
        let form = dialog.querySelector('form');
        let submit = form.querySelector('[type=submit]');
        let path = form.elements.namedItem('path');
        let label = form.elements.namedItem('label');
        let error = form.querySelector('[role=alert]');
        let thread = LLMAState.activeThreadId;
        let cancel = form.querySelector('[type=button]');
        cancel.onclick = () => dialog.close();
        dialog.onclose = () => dialog.remove();
        dialog.oncancel = event => {
            if (submit.disabled) {
                event.preventDefault();
            }
        };
        let suggested = '';
        path.oninput = () => {
            if (!label.value.trim() || label.value == suggested) {
                suggested = (path.value.trim().split(/[\\/]/).filter(Boolean).pop() || '').slice(0, 80);
                label.value = suggested;
            }
        };
        form.onsubmit = async event => {
            event.preventDefault();
            let name = label.value.trim();
            if (submit.disabled || !name || !path.value.trim()) {
                error.textContent = translate('Enter a path and a name.');
                return;
            }
            submit.disabled = cancel.disabled = true;
            try {
                let roots = await llmaRequest('LLMAssistantGetWorkspaceRoots', {});
                if (!roots?.success) {
                    throw new Error(roots?.error || translate('Cannot list folders.'));
                }
                let saved = roots.roots.find(root => root.path.replaceAll('\\', '/') == path.value.trim().replaceAll('\\', '/'));
                if (!saved) {
                    if (roots.roots.some(root => root.label.toLowerCase() == name.toLowerCase())) {
                        throw new Error(translate('Choose a different workspace name.'));
                    }
                    let id = 'project-' + llmaGenerateId().replace(/[^a-z0-9]/gi, '').slice(0, 22).toLowerCase();
                    saved = await llmaRequest('LLMAssistantSaveWorkspaceRoot', { id, path: path.value.trim(), label: name });
                    if (!saved?.success) {
                        throw new Error(saved?.error || translate('Could not register folder.'));
                    }
                }
                await this.loadWorkspaces();
                let workspace = 'root:' + saved.id;
                if (!this.workspaces.some(item => item.id == workspace)) {
                    throw new Error(translate('Folder unavailable. Check the server path.'));
                }
                dialog.close();
                if (assign && thread == LLMAState.activeThreadId) {
                    await this.setWorkspace(workspace);
                }
                else if (!assign) {
                    llmaRenderThreadList(LLMAState.threads);
                }
            }
            catch (ex) {
                error.textContent = ex.message;
            }
            finally {
                submit.disabled = cancel.disabled = false;
            }
        };
        dialog.showModal();
    }

    /** Ask for a private workspace name and optional starter instructions without browser-native dialogs. */
    newWorkspaceDialog() {
        return new Promise(resolve => {
            let dialog = document.createElement('dialog');
            dialog.className = 'llma-folder-dialog';
            dialog.setAttribute('aria-labelledby', 'llma-new-workspace-title');
            dialog.innerHTML = `<form class="d-flex flex-column gap-3">
                <h5 id="llma-new-workspace-title">${translate('New workspace')}</h5>
                <label>${translate('Workspace name (lowercase letters, digits, - and _; start with a letter or digit)')}
                    <input class="form-control" name="name" required pattern="[a-z0-9](?:[a-z0-9_]|-){0,39}" maxlength="40" autocomplete="off" autofocus></label>
                <label class="d-flex gap-2 align-items-start"><input type="checkbox" name="starter">
                    ${translate('Add starter agent instructions for SwarmUI work (AGENTS.md)')}</label>
                <div class="d-flex justify-content-end gap-2">
                    <button class="basic-button" type="button">${translate('Cancel')}</button>
                    <button class="basic-button btn-primary" type="submit">${translate('Create workspace')}</button>
                </div></form>`;
            document.body.appendChild(dialog);
            let result = null;
            let form = dialog.querySelector('form');
            form.querySelector('[type=button]').onclick = () => dialog.close();
            form.onsubmit = event => {
                event.preventDefault();
                result = { name: form.elements.namedItem('name').value.trim(), template: form.elements.namedItem('starter').checked ? 'swarmui' : 'blank' };
                dialog.close();
            };
            dialog.onclose = () => {
                dialog.remove();
                resolve(result);
            };
            dialog.showModal();
        });
    }

    /** The dropdown changed: switch workspace, or make a new one. */
    async onPickWorkspace(value) {
        if (this.creatingThread) {
            llmaShowToast(translate('Wait for the new chat to finish opening before changing projects.'), 'info');
            this.fillPicker();
            return;
        }
        let threadId = LLMAState.activeThreadId;
        if (value == '__open__') {
            this.fillPicker();
            if (this.canManageRoots) {
                this.openExistingFolder();
            }
            return;
        }
        if (value == '__new__') {
            this.fillPicker();
            let selection = await this.newWorkspaceDialog();
            if (!selection) {
                this.fillPicker();
                return;
            }
            let reply = await llmaUserAction(() => llmaRequest('LLMAssistantCreateWorkspace', selection), translate('Could not make the workspace'));
            if (!reply) {
                this.fillPicker();
                return;
            }
            if (reply.warning) {
                llmaShowToast(reply.warning, 'error');
            }
            await this.loadWorkspaces();
            if (threadId != LLMAState.activeThreadId || LLMAState.isGenerating) {
                this.fillPicker();
                return;
            }
            value = reply.id;
        }
        await this.setWorkspace(value);
    }

    /** Discard pending reads and UI state belonging to a different workspace. */
    invalidateWorkspace() {
        this.scopeVersion++;
        this.readVersion++;
        this.changeVersion++;
        this.treeVersion++;
        this.fileFilter = '';
        this.searchResults = null;
        this.terminalScroll = null;
        this.reverted = false;
        this.live.clear();
        this.dirty = false;
        this.legacyJournal = null;
    }

    /** Points the chat at a workspace (or remembers it for the chat that is about to be made). */
    async setWorkspace(id, { restoreDraft = true, confirmProject = false, detachProject = false } = {}) {
        if (this.creatingThread) {
            llmaShowToast(translate('Wait for the new chat to finish opening before changing projects.'), 'info');
            return false;
        }
        let reviewedDetach = detachProject && (!!this.scopeToken || !!this.detachSourceCandidate);
        if (LLMAState.activeThreadId && this.workspaceUnconfirmed.has(LLMAState.activeThreadId) && !reviewedDetach) {
            llmaShowToast(this.workspaceBlockMessage(), 'error');
            this.fillPicker();
            return false;
        }
        let previous = (LLMAState.activeThreadId ? this.workspaceId : this.pendingWorkspace || this.workspaceId) || 'user:default';
        let next = id || 'user:default';
        if ((previous != next || confirmProject) && (document.getElementById('llma-input')?.value || llmaAttachmentReading() || LLMAState.attachedImage || llmaChatDocuments.hasPending())) {
            llmaShowToast(translate('Send or clear the current draft and attachments before changing projects.'), 'info');
            this.fillPicker();
            return false;
        }
        if (!LLMAState.activeThreadId) {
            this.pendingWorkspace = id;
            this.workspaceId = '';
            this.fillPicker();
            if (previous != next && restoreDraft) this.restoreDraft();
            return true;
        }
        let threadId = LLMAState.activeThreadId;
        let pick = ++this.workspacePickSequence;
        let initialScopeVersion = this.scopeVersion;
        while (this.workspaceChange) {
            await this.workspaceChange;
        }
        if (threadId != LLMAState.activeThreadId) {
            return false;
        }
        let heldUnconfirmed = reviewedDetach && llmaLeafCoordinator.unconfirmed.has(threadId);
        if (heldUnconfirmed) llmaLeafCoordinator.unconfirmed.delete(threadId);
        let release = llmaLeafCoordinator.acquire(threadId);
        if (heldUnconfirmed) llmaLeafCoordinator.unconfirmed.add(threadId);
        if (!release) { this.fillPicker(); return false; }
        this.workspaceRevisions.set(threadId, this.workspaceRevision(threadId) + 1);
        this.workspaceChangeThread = threadId;
        this.workspaceChange = this.saveWorkspace(threadId, id, confirmProject, detachProject);
        this.fillPicker();
        this.syncWorkspaceControls();
        try {
            return await this.workspaceChange;
        }
        finally {
            this.workspaceChange = null;
            this.workspaceChangeThread = null;
            this.fillPicker();
            this.syncWorkspaceControls();
            release();
            // File and change listings hold server leases that would block a queued switch.
            // If the last choice was cancelled, still draw the preceding confirmed workspace.
            if (pick == this.workspacePickSequence && threadId == LLMAState.activeThreadId
                && initialScopeVersion != this.scopeVersion && !this.workspaceBlocked) {
                this.refreshChanges();
                this.renderPanel();
            }
        }
    }

    /** Choose a standalone workspace without deleting the project chat or its files. */
    detachProjectDialog() {
        let threadId = LLMAState.activeThreadId;
        if (!threadId || !this.project || document.querySelector('.llma-detach-project-dialog')) return;
        if (!this.workspaces.length) { llmaShowToast(translate('No workspace is available.'), 'error'); return; }
        let dialog = document.createElement('dialog');
        dialog.className = 'llma-folder-dialog llma-detach-project-dialog';
        let options = this.workspaces.map(workspace => `<option value="${llmaEscapeHtml(workspace.id)}">${llmaEscapeHtml(workspace.label)} (${llmaEscapeHtml(workspace.id)})</option>`).join('');
        dialog.innerHTML = `<form class="d-flex flex-column gap-3"><h5>${translate('Detach this chat from its project?')}</h5>`
            + `<p>${translate('The conversation and files stay in place. Choose one workspace for future code tasks; its folder will be shown for confirmation.')}</p>`
            + (Object.keys(this.worktrees || {}).length ? `<p>${translate('All worktree bindings in this chat will be released. Their files will be preserved; the selected workspace may contain other changes.')}</p>` : '')
            + `<label>${translate('Standalone workspace')}<select class="form-select" name="workspace">${options}</select></label>`
            + `<div class="d-flex gap-2 justify-content-end"><button type="button" class="basic-button llma-detach-cancel">${translate('Cancel')}</button>`
            + `<button type="submit" class="basic-button btn-primary">${translate('Review and detach')}</button></div></form>`;
        document.body.appendChild(dialog);
        let form = dialog.querySelector('form');
        let select = form.querySelector('[name=workspace]');
        if (this.workspaces.some(workspace => workspace.id == this.workspaceId)) select.value = this.workspaceId;
        form.querySelector('.llma-detach-cancel').onclick = () => dialog.close();
        dialog.onclose = () => dialog.remove();
        form.onsubmit = async event => {
            event.preventDefault();
            if (threadId != LLMAState.activeThreadId) { dialog.close(); return; }
            let submit = form.querySelector('[type=submit]');
            submit.disabled = true;
            let done = await this.setWorkspace(select.value, { confirmProject: true, detachProject: true });
            submit.disabled = false;
            if (done || threadId != LLMAState.activeThreadId) dialog.close();
        };
        dialog.showModal();
    }

    /** Serialize writes so the last selection and the server agree, even when responses are delayed. */
    async saveWorkspace(threadId, id, confirmProject = false, detachProject = false) {
        let requested = id || 'user:default';
        let actual = null;
        let failure = '';
        let uncertain = false;
        let mutationSent = false;
        let project = this.project && llmaProjects.projects.find(item => item.id == this.project.id);
        let projectConfirmed = !this.project;
        let actualProject = this.project ? { ...this.project } : null;
        let previousScope = this.scopeToken;
        let actualScope = previousScope;
        const workspaceValue = value => {
            if (value === null || value === undefined || value === '') return 'user:default';
            if (typeof value != 'string' || !value.trim()) throw new Error('Invalid workspace');
            return value;
        };
        try {
            if (this.project && !project && !detachProject) throw new Error(translate('This project is unavailable.'));
            let sourceWorkspace = this.workspaceId || 'user:default';
            let sourceScope = this.scopeToken;
            let unboundSource = detachProject ? this.detachSourceCandidate : null;
            let preview = await llmaRequest('LLMAssistantPreviewWorkspaceBinding', { threadId, workspaceId: requested, expectedWorkspace: sourceWorkspace,
                expectedScope: sourceScope, expectedProjectRevision: project?.revision || 0, detachProject, expectedUnboundSource: unboundSource });
            if (!preview?.success || !preview.scopeCandidate) throw new Error(preview?.error || translate('Could not inspect the target workspace.'));
            if (threadId != LLMAState.activeThreadId) return false;
            if (preview.requiresConfirmation || confirmProject || (project && project.revision != actualProject?.revision)) {
                if (!Array.isArray(preview.folders) || !preview.folders.length || preview.folders.some(folder => !folder.path))
                    throw new Error(translate('A target project folder is unavailable.'));
                let folders = preview.folders.map(folder => `${folder.workspaceId}: ${folder.path}`).join('\n');
                if (!confirm(`${translate('Confirm the target folders for this chat:')}\n\n${folders}`)) return false;
            }
            mutationSent = true;
            let result = detachProject
                ? await llmaRequest('LLMAssistantDetachThreadProject', { threadId, expectedProjectId: actualProject?.id, workspaceId: requested,
                    expectedWorkspace: sourceWorkspace, expectedScope: sourceScope, expectedTargetScope: preview.scopeCandidate, expectedUnboundSource: unboundSource })
                : project
                ? await llmaRequest('LLMAssistantRefreshThreadProject', { threadId, projectId: project.id, expectedProjectRevision: project.revision, workspaceId: id, expectedWorkspace: sourceWorkspace, expectedScope: sourceScope, expectedTargetScope: preview.scopeCandidate })
                : await llmaRequest('LLMAssistantSetThreadWorkspace', { threadId, workspaceId: id, expectedWorkspace: sourceWorkspace, expectedScope: sourceScope, expectedTargetScope: preview.scopeCandidate });
            if (!result?.success) {
                failure = result?.error || translate('Workspace assignment failed');
            }
            else {
                let updated = project || detachProject ? (typeof result.thread == 'string' ? JSON.parse(result.thread) : result.thread) : null;
                if (detachProject && (!updated || updated.id != threadId || updated.projectId)) throw new Error('Missing detach confirmation');
                if (!detachProject && project && (!updated || updated.id != threadId || updated.projectId != project.id || updated.projectRevision != project.revision)) throw new Error('Missing project confirmation');
                if (!project && !detachProject && !Object.prototype.hasOwnProperty.call(result, 'workspace')) throw new Error('Missing workspace confirmation');
                actual = workspaceValue(project || detachProject ? updated.workspace : result.workspace);
                if (actual != requested) { actual = null; uncertain = true; }
                if (detachProject && actual != null) {
                    actualProject = null;
                    projectConfirmed = true;
                }
                else if (project && actual != null) {
                    actualProject = { id: updated.projectId, revision: updated.projectRevision };
                    projectConfirmed = true;
                }
                if (actual != null) actualScope = project || detachProject ? updated.scopeToken : result.scopeToken;
                if (actual != null && (typeof actualScope != 'string' || !actualScope)) {
                    actual = null;
                    throw new Error('Missing workspace scope confirmation');
                }
            }
        }
        catch (error) {
            failure = llmaShortError(error) || translate('Could not change the workspace');
            uncertain = mutationSent;
        }
        if (actual === null) {
            this.workspaceUnconfirmed.add(threadId);
            llmaLeafCoordinator.unconfirmed.add(threadId);
            try {
                let reply = await llmaRequest('LLMAssistantGetThread', { threadId });
                let thread = typeof reply?.thread == 'string' ? JSON.parse(reply.thread) : reply?.thread;
                if (!thread || thread.id != threadId) throw new Error('Chat unavailable');
                actual = workspaceValue(thread.workspace);
                actualProject = thread.projectId ? { id: thread.projectId, revision: thread.projectRevision } : null;
                if (detachProject) projectConfirmed = !thread.projectId;
                else if (project) projectConfirmed = thread.projectId == project.id && thread.projectRevision == project.revision;
                actualScope = thread.scopeToken || null;
                // A transport failure may mean the write is still in flight even if this read is older.
                if (uncertain && (actual != requested || !actualScope || actualScope == previousScope)) actual = null;
            }
            catch { actual = null; }
        }
        if (actual === null) {
            let message = failure ? `${failure} ${translate('Reopen the chat before continuing.')}`
                : translate('Could not confirm this chat’s workspace. Reopen the chat before continuing.');
            llmaShowToast(message, 'error');
            return false;
        }
        this.workspaceUnconfirmed.delete(threadId);
        llmaLeafCoordinator.unconfirmed.delete(threadId);
        let actualId = actual == 'user:default' && !id ? '' : actual;
        if (actual != requested || !projectConfirmed) llmaShowToast(failure || translate('Could not change the workspace.'), 'error');
        if (threadId != LLMAState.activeThreadId) {
            let meta = LLMAState.threads.find(t => t.id == threadId);
            if (meta) { meta.workspace = actualId; meta.projectId = actualProject?.id; meta.projectRevision = actualProject?.revision; llmaRenderThreadList(LLMAState.threads); }
            return actual == requested && projectConfirmed;
        }
        {
            let stale = this.reverted || (this.workspaceId || 'user:default') != actual;
            this.invalidateWorkspace();
            this.reverted = stale;
            this.workspaceId = actualId;
            this.project = actualProject;
            this.scopeToken = actualScope;
            if (detachProject && !actualProject) { this.detachSourceCandidate = null; this.worktrees = {}; }
            this.pendingWorkspace = '';
            let meta = LLMAState.threads.find(t => t.id == LLMAState.activeThreadId);
            if (meta) {
                meta.workspace = actualId;
                meta.projectId = actualProject?.id;
                meta.projectRevision = actualProject?.revision;
                llmaRenderThreadList(LLMAState.threads);
            }
            this.listings.clear();
            this.openFolders.clear();
            this.viewing = null;
            // The changes belong to the workspace they were made in: the list starts over.
            this.changes = [];
            this.changesError = null;
            this.openDiffs.clear();
            this.diffs.clear();
        }
        return actual == requested && projectConfirmed;
    }

    // ---- the panel ----------------------------------------------------------------------------------------

    /** Draws the Workspace panel: Files, Changes, Terminal and Tasks tabs. */
    renderPanel() {
        let inner = document.getElementById('llma-panel-inner');
        if (!inner || !this.isCode) {
            return;
        }
        let oldTerminal = inner.querySelector('.llma-terminal');
        if (oldTerminal) {
            this.saveTerminalPosition(oldTerminal);
        }
        let open = n => (this.tab == n ? ' active' : '');
        let badge = n => (n > 0 ? ` <span class="badge text-bg-secondary">${n}</span>` : '');
        // The panel is redrawn whole (also when a refresh lands later): a tab button that had focus keeps it.
        let focused = inner.contains(document.activeElement) ? document.activeElement.dataset.codeTab : null;
        // A list of buttons rather than a tab list: the reload button sits in the same row, which a tab list may not hold.
        let refresh = translate({ files: 'Reload the file list', changes: 'Refresh changes', tasks: 'Refresh tasks and agents', terminal: 'Refresh terminal' }[this.tab]);
        let current = n => (this.tab == n ? ' aria-current="true"' : '');
        inner.innerHTML = `<ul class="nav nav-tabs llma-code-tabs">`
            + `<li class="nav-item"><button type="button" class="nav-link${open('files')}" data-code-tab="files"${current('files')}>${translate('Files')}</button></li>`
            + `<li class="nav-item"><button type="button" class="nav-link${open('changes')}" data-code-tab="changes"${current('changes')}>${translate('Changes')}${badge(this.changes.length)}</button></li>`
            + `<li class="nav-item"><button type="button" class="nav-link${open('terminal')}" data-code-tab="terminal"${current('terminal')}>${translate('Terminal')}${badge(this.bashCalls().length)}</button></li>`
            + `<li class="nav-item"><button type="button" class="nav-link${open('tasks')}" data-code-tab="tasks"${current('tasks')}>${translate('Tasks')}${badge(this.todos.length)}</button></li>`
            + (LLMAState.activeThreadId && !this.project ? `<li class="nav-item"><button type="button" class="btn btn-sm llma-review-workspace" title="${translate('Review this chat’s workspace')}">${translate('Review folder')}</button></li>` : '')
            + (LLMAState.activeThreadId && this.project ? `<li class="nav-item"><button type="button" class="btn btn-sm llma-detach-project">${translate('Detach project')}</button></li>` : '')
            + (LLMAState.activeThreadId && this.project ? `<li class="nav-item"><button type="button" class="btn btn-sm llma-manage-worktree">${translate('Worktrees')}</button></li>` : '')
            + (LLMAState.activeThreadId && this.project ? `<li class="nav-item"><button type="button" class="btn btn-sm llma-preview-stack">${translate('PR stack')}</button></li>` : '')
            + `<li class="nav-item ms-auto"><button type="button" class="basic-button llma-wide-toggle" aria-label="${translate('Expand workspace')}" aria-pressed="${document.getElementById('llma-container').classList.contains('llma-wide')}">&#x2194;</button></li>`
            + `<li class="nav-item"><button type="button" class="btn btn-sm llma-code-refresh" title="${refresh}" aria-label="${refresh}">&#x21BB;</button></li>`
            + '</ul>' + (this.worktrees?.[this.workspaceId || 'user:default'] ? `<div class="small p-2">${translate('Worktree created on branch')}: ${llmaEscapeHtml(this.worktrees[this.workspaceId || 'user:default'].branch)}</div>` : '') + (this.sharedOutputWorkspaces ? `<div class="llma-shared-output-warning small p-2" role="note">${translate('User workspace folders are shared between Code users on this server. Do not treat their files as private.')}</div>` : '')
            + '<div class="llma-code-body" id="llma-code-body"></div>';
        for (let button of inner.querySelectorAll('[data-code-tab]')) {
            button.addEventListener('click', () => {
                this.tab = button.dataset.codeTab;
                this.renderPanel();
                if (this.tab == 'changes') {
                    // Files change outside the chat too (the user's editor, a command): opening the tab looks again.
                    this.refreshChanges();
                }
            });
        }
        inner.querySelector('.llma-wide-toggle').onclick = event => {
            event.currentTarget.setAttribute('aria-pressed', document.getElementById('llma-container').classList.toggle('llma-wide'));
        };
        inner.querySelector('.llma-code-refresh').addEventListener('click', () => this.reload());
        inner.querySelector('.llma-review-workspace')?.addEventListener('click', () => this.setWorkspace(this.workspaceId || 'user:default', { confirmProject: true }));
        inner.querySelector('.llma-detach-project')?.addEventListener('click', () => this.detachProjectDialog());
        inner.querySelector('.llma-manage-worktree')?.addEventListener('click', () => llmaProjects.worktreeDialog());
        inner.querySelector('.llma-preview-stack')?.addEventListener('click', () => llmaProjects.previewStack());
        if (focused) {
            inner.querySelector(`[data-code-tab="${focused}"]`)?.focus();
        }
        if (this.tab == 'tasks') {
            this.renderTasks();
            let body = document.getElementById('llma-code-body');
            this.renderVerification(body);
            this.renderAgents(body);
        }
        else if (this.tab == 'changes') {
            this.renderChanges();
        }
        else if (this.tab == 'terminal') {
            this.renderTerminal();
        }
        else {
            this.renderFiles();
        }
    }

    /** Drops what was loaded and shows the tab again (the tree, or the list of changes). */
    async reload() {
        this.searchResults = null;
        this.listings.clear();
        if (this.tab == 'changes') {
            await this.refreshChanges();
            return;
        }
        if (this.tab == 'terminal') {
            this.renderTerminal();
        }
        if (this.tab == 'tasks') {
            await llmaLoadThreads();
            if (this.tab == 'tasks' && this.isCode) {
                this.renderPanel();
            }
        }
        if (this.tab == 'files') {
            if (this.viewing) {
                await this.openFile(this.viewing.path, this.viewing.startLine);
            }
            await this.renderFiles();
        }
    }

    // ---- changes ------------------------------------------------------------------------------------------

    /** Asks the server which files the assistant's file tools changed, and redraws the tab (and its badge). */
    async refreshChanges(threadId) {
        let version = ++this.changeVersion;
        threadId = threadId || LLMAState.activeThreadId;
        if (!threadId || !this.canUse || (this.isCode && !this.scopeToken)) {
            this.changes = [];
            return;
        }
        let reply = null;
        let changeError = null;
        try {
            reply = await llmaRequest('LLMAssistantListWorkspaceChanges', { threadId: threadId, source: this.changeSource, expectedWorkspace: this.workspaceId || 'user:default', expectedScope: this.scopeToken });
        }
        catch (ex) {
            changeError = llmaShortError(ex);
            reply = null;
        }
        if (version != this.changeVersion || threadId != LLMAState.activeThreadId) {
            return;
        }
        this.changes = reply?.success ? reply.changes : [];
        this.changesError = reply?.success ? null : (reply?.error || changeError || translate('Could not list the changes.'));
        this.legacyJournal = null;
        if (!reply?.success && this.changeSource == 'session') {
            try {
                let legacy = await llmaRequest('LLMAssistantInspectLegacyJournal', { threadId, expectedWorkspace: this.workspaceId || 'user:default', expectedScope: this.scopeToken });
                if (version != this.changeVersion || threadId != LLMAState.activeThreadId) return;
                if (legacy?.available && legacy.journal) {
                    this.legacyJournal = legacy.journal;
                    this.changesError = translate(legacy.journal.action == 'startFresh'
                        ? 'This folder registration changed. Review the old history before starting a new one.'
                        : 'This older change history needs your confirmation before it can be used.');
                }
            }
            catch { /* An unavailable or damaged journal remains untouched. */ }
        }
        if (version != this.changeVersion || threadId != LLMAState.activeThreadId) return;
        this.diffs.clear();
        if (this.isCode && this.tab == 'changes') {
            this.renderChanges();
        }
        if (this.isCode) {
            let button = document.querySelector('[data-code-tab="changes"]');
            if (button) {
                button.textContent = translate('Changes');
                if (this.changes.length) {
                    let badge = createDiv('', 'badge text-bg-secondary');
                    badge.textContent = this.changes.length;
                    button.append(' ', badge);
                }
            }
        }
    }

    /** The Changes tab: every file changed, each with its diff to open; what "changed" means is the picked view (this chat's edits, or git HEAD). */
    renderChanges() {
        let body = document.getElementById('llma-code-body');
        if (!body) {
            return;
        }
        if (LLMAState.activeThreadId && !this.scopeToken) {
            body.innerHTML = `<div class="text-muted p-2">${translate('Confirm this chat’s workspace to view its changes.')}</div>`;
            return;
        }
        let head = this.changeSource == 'head';
        let toggle = `<div class="btn-group btn-group-sm llma-change-source" role="group" aria-label="${translate('What counts as a change')}">`
            + `<button type="button" class="basic-button${head ? '' : ' btn-primary active'}" aria-pressed="${!head}" data-change-source="session">${translate('This chat')}</button>`
            + `<button type="button" class="basic-button${head ? ' btn-primary active' : ''}" aria-pressed="${head}" data-change-source="head" title="${translate('Everything that differs from the repository\'s HEAD')}">${translate('vs HEAD')}</button>`
            + `</div>`;
        if (this.changes.length == 0) {
            let empty = this.changesError ? llmaEscapeHtml(this.changesError) : head
                ? translate('Nothing differs from HEAD.')
                : translate('No changes. Files the assistant writes or edits show here with what changed, and can be put back.') + '<br><span class="small">' + translate('Changes made by commands it runs are not tracked.') + '</span>';
            body.innerHTML = `<div class="d-flex align-items-center gap-2 border-bottom px-2 py-1">${toggle}<span class="flex-grow-1"></span></div><div class="text-muted p-2">${empty}</div>`;
            if (!head && this.legacyJournal) {
                let button = document.createElement('button');
                button.type = 'button';
                button.className = 'basic-button llma-review-legacy-journal';
                button.textContent = translate(this.legacyJournal.action == 'startFresh' ? 'Review and start new history' : 'Review older change history');
                button.addEventListener('click', () => this.reviewLegacyJournal());
                body.appendChild(button);
            }
        }
        else {
            let kinds = { created: ['text-bg-success', translate('new')], modified: ['text-bg-primary', translate('edited')], deleted: ['text-bg-danger', translate('deleted')] };
            let rows = this.changes.map(change => {
                let [style, label] = kinds[change.status] || kinds.modified;
                let counts = change.added == null ? '' : `<span class="text-success">+${change.added}</span> <span class="text-danger">&minus;${change.removed}</span>`;
                let note = change.binary ? translate('binary file') : change.large ? translate('too large to show') : '';
                let open = this.openDiffs.has(change.path);
                return `<li class="list-group-item bg-transparent llma-change" data-path="${llmaEscapeHtml(change.path)}">`
                    + `<div class="d-flex align-items-center gap-2">`
                    + `<button type="button" class="btn btn-sm llma-change-toggle" aria-expanded="${open}" title="${translate('Show what changed')}">${open ? '&#9662;' : '&#9656;'}</button>`
                    + `<span class="badge ${style}">${label}</span>`
                    + `<span class="flex-grow-1 text-truncate llma-change-path" title="${llmaEscapeHtml(change.path)}">${llmaEscapeHtml(change.path)}</span></div>`
                    // The panel is narrow: the path gets a row of its own and the counts and the button sit under it.
                    + `<div class="d-flex align-items-center gap-2 ps-4 pt-1">`
                    + `<span class="small flex-grow-1">${counts || llmaEscapeHtml(note)}</span>`
                    + `<button type="button" class="basic-button llma-change-revert"${change.revertable ? '' : ' disabled'} title="${change.revertable ? translate('Put the file back as it was before the assistant changed it') : head ? translate('Reverting is git\'s job: use a git command for this view') : translate('The earlier version was too large to keep')}">${translate('Revert')}</button>`
                    + `</div>`
                    + `${change.conflict ? `<div class="small text-warning ps-4">${translate('Changed since the assistant last wrote it.')}</div>` : ''}`
                    + `<div class="llma-change-diff"></div></li>`;
            }).join('');
            // "Revert all" only makes sense for the journal's view: the vs-HEAD view is not the journal's to undo.
            let revertAll = head ? '' : `<button type="button" class="basic-button llma-change-revert-all">${translate('Revert all')}</button>`;
            body.innerHTML = `<div class="d-flex align-items-center gap-2 border-bottom px-2 py-1">${toggle}<span class="flex-grow-1 small">${this.changes.length == 1 ? translate('1 file changed') : translate('{0} files changed').replace('{0}', this.changes.length)}</span>${revertAll}</div>`
                + `<ul class="list-group list-group-flush llma-changes-list">${rows}</ul>`;
        }
        for (let button of body.querySelectorAll('[data-change-source]')) {
            button.addEventListener('click', () => this.setChangeSource(button.dataset.changeSource));
        }
        if (this.changes.length == 0) {
            return;
        }
        for (let row of body.querySelectorAll('.llma-change')) {
            let path = row.dataset.path;
            row.querySelector('.llma-change-toggle').addEventListener('click', () => this.toggleDiff(path));
            row.querySelector('.llma-change-path').addEventListener('click', () => this.toggleDiff(path));
            row.querySelector('.llma-change-revert').addEventListener('click', () => this.revert(path));
            if (this.openDiffs.has(path)) {
                this.drawDiff(row, path);
            }
        }
        body.querySelector('.llma-change-revert-all')?.addEventListener('click', () => this.revert(''));
    }

    /** Shows the inspected path and files; only an explicit confirmation can bind the old journal. */
    async reviewLegacyJournal() {
        let journal = this.legacyJournal;
        let threadId = LLMAState.activeThreadId;
        let expectedWorkspace = this.workspaceId || 'user:default';
        let expectedScope = this.scopeToken;
        if (!journal || !threadId || !expectedScope) return;
        let dialog = document.createElement('dialog');
        dialog.className = 'llma-folder-dialog llma-legacy-journal-dialog';
        let fresh = journal.action == 'startFresh';
        dialog.innerHTML = `<form class="d-flex flex-column gap-3"><h5>${translate(fresh ? 'Start new change history' : 'Review older change history')}</h5>`
            + `<p>${translate(fresh ? 'This folder is a different registration from the saved history. Start a separate empty history for it; old changes cannot be reverted into this folder.' : 'Confirm that these saved changes belong to this exact folder. Choosing the wrong folder could make a later Revert replace its files.')}</p>`
            + `<strong>${translate('Current folder')}</strong><code class="text-break">${llmaEscapeHtml(journal.workspacePath)}</code>`
            + (fresh && journal.previousWorkspacePath ? `<strong>${translate('Previous folder')}</strong><code class="text-break">${llmaEscapeHtml(journal.previousWorkspacePath)}</code>` : '')
            + `<span>${llmaEscapeHtml(journal.workspaceId)}</span><strong>${translate('Files in the saved history')}</strong>`
            + `<pre class="text-break">${llmaEscapeHtml((journal.paths || []).join('\n') || translate('(no files)'))}</pre>`
            + `<p>${translate('The original history is backed up. No files will be restored now; Revert remains a separate action.')}</p>`
            + `<label><input type="checkbox" required> ${translate(fresh ? 'I understand the new history starts empty and preserves the old history separately.' : 'I verified that this exact folder belongs to this saved history.')}</label>`
            + `<div class="d-flex gap-2 justify-content-end"><button type="button" class="basic-button llma-legacy-cancel">${translate('Cancel')}</button>`
            + `<button type="submit" class="basic-button btn-primary">${translate(fresh ? 'Start new history' : 'Confirm and recover history')}</button></div></form>`;
        document.body.appendChild(dialog);
        let form = dialog.querySelector('form');
        form.querySelector('.llma-legacy-cancel').onclick = () => dialog.close();
        let done;
        let closed = new Promise(resolve => { done = resolve; });
        dialog.onclose = () => { dialog.remove(); done(); };
        form.onsubmit = async event => {
            event.preventDefault();
            if (threadId != LLMAState.activeThreadId || expectedScope != this.scopeToken || expectedWorkspace != (this.workspaceId || 'user:default')) {
                dialog.close();
                llmaShowToast(translate('The workspace changed. Review the history again.'), 'error');
                return;
            }
            let submit = form.querySelector('[type=submit]');
            submit.disabled = true;
            let result = await llmaUserAction(() => llmaRequest('LLMAssistantRecoverLegacyJournal', { threadId, expectedWorkspace, expectedScope,
                candidate: journal.candidate, confirmed: true }), translate('Could not recover the change history'));
            submit.disabled = false;
            if (result?.success) {
                dialog.close();
                if (threadId == LLMAState.activeThreadId && expectedScope == this.scopeToken) await this.refreshChanges(threadId);
            }
        };
        dialog.showModal();
        await closed;
    }

    /** Switches the Changes tab between the chat's own edits and everything that differs from git HEAD, and reloads the list. */
    async setChangeSource(source) {
        if (source == this.changeSource) {
            return;
        }
        this.changeSource = source == 'head' ? 'head' : 'session';
        this.changes = [];
        this.changesError = translate('Loading.');
        this.renderChanges();
        this.openDiffs.clear();
        this.diffs.clear();
        await this.refreshChanges();
    }

    /** Opens or closes one file's diff. */
    async toggleDiff(path) {
        if (this.openDiffs.has(path)) {
            this.openDiffs.delete(path);
        }
        else {
            this.openDiffs.add(path);
        }
        this.renderChanges();
    }

    /** Fills a change row with its diff, loading it the first time. */
    async drawDiff(row, path) {
        let version = this.changeVersion;
        let holder = row.querySelector('.llma-change-diff');
        if (!this.diffs.has(path)) {
            let reply = await llmaUserAction(() => llmaRequest('LLMAssistantGetWorkspaceChange', { threadId: LLMAState.activeThreadId, path: path, source: this.changeSource, expectedWorkspace: this.workspaceId || 'user:default', expectedScope: this.scopeToken }), translate('Could not load the change'));
            if (version != this.changeVersion || !holder?.isConnected) {
                return;
            }
            if (!reply) {
                this.openDiffs.delete(path);
                return;
            }
            this.diffs.set(path, reply.change);
        }
        let change = this.diffs.get(path);
        if (!holder || !document.body.contains(holder)) {
            return;
        }
        if (change.diff) {
            let bar = createDiv('', 'd-flex flex-wrap gap-1');
            holder.appendChild(bar);
            this.action(bar, 'Copy diff', () => this.copy(change.diff));
            this.action(bar, 'Reference', () => this.reference(path));
            let diff = llmaRenderDiff(change.diff);
            let hunks = diff.querySelectorAll('.llma-diff-hunk');
            if (hunks.length > 1) {
                let current = -1;
                this.action(bar, 'Next hunk', () => {
                    current = (current + 1) % hunks.length;
                    hunks[current].scrollIntoView({ block: 'nearest' });
                });
            }
            let split = this.action(bar, 'Side by side', () => {
                let active = diff.classList.toggle('llma-split-diff');
                split.setAttribute('aria-pressed', active);
            });
            split.setAttribute('aria-pressed', false);
            holder.appendChild(diff);
            if (change.diffTruncated) {
                let note = document.createElement('div');
                note.className = 'small text-muted px-2';
                note.textContent = translate('Only the first part of the change is shown.');
                holder.appendChild(note);
            }
        }
        else {
            holder.innerHTML = `<div class="small text-muted px-2 py-1">${change.binary ? translate('This is not a text file, so there is no diff to show.') : change.large ? translate('The file is too large to show a diff.') : translate('Nothing differs in the lines.')}</div>`;
        }
    }

    /** Puts one file (or, with an empty path, every changed file) back as it was. A file changed since the assistant wrote it asks before it is overwritten. */
    async revert(path) {
        let version = this.scopeVersion;
        let threadId = LLMAState.activeThreadId;
        let expectedWorkspace = this.workspaceId || 'user:default';
        let expectedScope = this.scopeToken;
        let what = path == '' ? translate('Put every changed file back as it was before the assistant changed it?') : translate('Put {0} back as it was before the assistant changed it?').replace('{0}', path);
        if (!confirm(what)) {
            return;
        }
        let reply = await llmaUserAction(() => llmaRequest('LLMAssistantRevertWorkspaceChange', { threadId, path: path, expectedWorkspace, expectedScope }), translate('Could not revert'));
        if (!reply || version != this.scopeVersion) {
            return;
        }
        if (reply.failed?.length > 0) {
            // Some files were put back and some could not be: say which.
            llmaShowToast(`${translate('Could not put back')} ${reply.failed.map(f => f.path).join(', ')}: ${reply.failed[0].error}`, 'error');
        }
        if (reply && reply.conflicts?.length > 0) {
            let list = reply.conflicts.join(', ');
            if (confirm(translate('{0} changed since the assistant last wrote it. Reverting would undo that too. Revert anyway?').replace('{0}', list))) {
                await llmaUserAction(() => llmaRequest('LLMAssistantRevertWorkspaceChange', { threadId, path: path, force: true, expectedWorkspace, expectedScope }), translate('Could not revert'));
            }
        }
        if (version != this.scopeVersion) {
            return;
        }
        this.reverted = true;
        this.readVersion++;
        this.listings.clear();
        this.viewing = null;
        await this.refreshChanges();
    }

    // ---- terminal -----------------------------------------------------------------------------------------

    /** The commands of this chat, in order: {id, command, workingDirectory, result}, from the saved tool calls of the messages showing. */
    bashCalls() {
        let calls = [];
        for (let message of LLMAState.messages || []) {
            for (let call of message.toolCalls || []) {
                if (!['code_bash', 'code_check'].includes(call.name)) {
                    continue;
                }
                let args = call.arguments;
                if (typeof args == 'string') {
                    try {
                        args = JSON.parse(args);
                    }
                    catch (ex) {
                        args = {};
                    }
                }
                calls.push({ id: call.id, command: call.name == 'code_check' ? 'code_check ' + (args?.name || '') : args?.command || '', result: call.result || null });
            }
        }
        return calls;
    }

    /** Retain scrollback only for the same workspace and thread. */
    saveTerminalPosition(screen) {
        if (screen.dataset.thread == LLMAState.activeThreadId && screen.dataset.workspace == this.workspaceId) {
            this.terminalScroll = screen.scrollHeight - screen.scrollTop - screen.clientHeight < 40 ? null : screen.scrollTop;
        }
    }

    /** Render the current command history without interrupting scrollback. */
    renderTerminal() {
        let body = document.getElementById('llma-code-body');
        if (!body) {
            return;
        }
        let old = body.querySelector('.llma-terminal');
        if (old) {
            this.saveTerminalPosition(old);
        }
        let calls = this.bashCalls();
        if (calls.length == 0) {
            body.innerHTML = `<div class="text-muted p-2">${translate('No commands yet. When the assistant runs a command, its output shows here as it happens.')}</div>`;
            return;
        }
        body.innerHTML = `<div class="llma-terminal" tabindex="0" role="log" aria-label="${translate('Terminal')}"></div>`;
        let screen = body.querySelector('.llma-terminal');
        screen.dataset.thread = LLMAState.activeThreadId;
        screen.dataset.workspace = this.workspaceId;
        for (let call of calls) {
            screen.appendChild(this.terminalEntry(call));
        }
        let controls = createDiv('', 'd-flex flex-wrap gap-1');
        body.prepend(controls);
        this.action(controls, 'Copy output', () => this.copy(screen.innerText));
        this.action(controls, 'Latest', () => {
            screen.scrollTop = screen.scrollHeight;
        });
        screen.scrollTop = this.terminalScroll ?? screen.scrollHeight;
    }

    /** One command as terminal rows: the prompt line, its output, and its status. */
    terminalEntry(call) {
        let entry = document.createElement('div');
        entry.className = 'llma-terminal-entry';
        entry.dataset.id = call.id;
        let prompt = document.createElement('div');
        prompt.className = 'llma-terminal-cmd';
        prompt.textContent = `$ ${call.command}`;
        entry.appendChild(prompt);
        let result = call.result;
        // The live lines keep stdout and stderr in the order they came; a reloaded chat has only the saved result, which holds them apart.
        let lines = this.live.get(call.id)?.lines || [];
        if (lines.length == 0 && result) {
            lines = [...this.splitLines(result.stdout, 'stdout'), ...this.splitLines(result.stderr, 'stderr')];
        }
        let out = document.createElement('div');
        out.className = 'llma-terminal-out';
        for (let line of lines) {
            out.appendChild(this.terminalRow(line.stream, line.text));
        }
        entry.appendChild(out);
        let status = document.createElement('div');
        status.className = 'llma-terminal-status';
        if (!result) {
            status.textContent = translate('running…');
        }
        else if (Array.isArray(result.checks)) {
            this.renderChecks(status, result);
        }
        else if (result.timedOut) {
            status.textContent = translate('stopped: it took too long');
        }
        else if (result.exitCode != null) {
            status.textContent = `[${translate('exit')} ${result.exitCode}]`;
        }
        else {
            status.textContent = result.error || translate('did not run');
        }
        entry.appendChild(status);
        return entry;
    }

    /** One line of output as a row. */
    terminalRow(stream, text) {
        let row = document.createElement('div');
        row.className = stream == 'stderr' ? 'llma-terminal-err' : 'llma-terminal-line';
        row.textContent = text;
        return row;
    }

    /** Text split into lines for the terminal, without the empty line a final newline leaves. */
    splitLines(text, stream) {
        if (!text) {
            return [];
        }
        return text.replace(/\n$/, '').split('\n').map(line => ({ stream: stream, text: line }));
    }

    /** A tool call began: a command gets its row in the Terminal tab at once. */
    onToolCall(call) {
        if (['code_bash', 'code_check'].includes(call?.name) && this.isCode) {
            if (this.tab == 'terminal') {
                this.renderTerminal();
            }
            this.updateTerminalBadge();
        }
    }

    /** Rewrites the command count on the Terminal tab without redrawing the panel (which would reset the tree's scroll and the viewer). */
    updateTerminalBadge() {
        let button = document.querySelector('.llma-code-tabs [data-code-tab="terminal"]');
        if (!button) {
            return;
        }
        let count = this.bashCalls().length;
        button.innerHTML = `${translate('Terminal')}${count > 0 ? ` <span class="badge text-bg-secondary">${count}</span>` : ''}`;
    }

    /** A running command printed something: it is kept, and shown at once when the Terminal tab is open. */
    onToolOutput(output) {
        if (!output?.id || typeof output.text != 'string') {
            return;
        }
        let record = this.live.get(output.id);
        if (!record) {
            record = { lines: [] };
            this.live.set(output.id, record);
        }
        let added = this.splitLines(output.text, output.stream);
        record.lines.push(...added);
        if (!this.isCode || this.tab != 'terminal') {
            return;
        }
        let screen = document.querySelector('#llma-code-body .llma-terminal');
        let entry = screen?.querySelector(`.llma-terminal-entry[data-id="${CSS.escape(output.id)}"]`);
        if (!screen || !entry) {
            this.renderTerminal();
            return;
        }
        // Follow the output only while the user is at the bottom: scrolling up to read must not be undone.
        let atBottom = screen.scrollHeight - screen.scrollTop - screen.clientHeight < 40;
        let out = entry.querySelector('.llma-terminal-out');
        for (let line of added) {
            out.appendChild(this.terminalRow(line.stream, line.text));
        }
        if (atBottom) {
            screen.scrollTop = screen.scrollHeight;
        }
    }

    /** Open a diagnostic using the same workspace file reader as the tree. */
    async reveal(path, line = 1) {
        if (!this.isCode || !this.canUse) {
            return;
        }
        this.tab = 'files';
        this.openPanel();
        if (window.innerWidth <= 1050) {
            document.getElementById('llma-asst-panel').classList.add('panel-open');
        }
        this.renderPanel();
        await this.openFile(path, Math.max(1, Number(line) || 1));
    }

    /** A successful tool request can still contain failed checks. */
    checksPassed(result) {
        return !result.error && result.success != false && result.checks?.length > 0
            && result.checks.every(check => check.success && check.exitCode == 0 && !check.timedOut && !check.error)
            && !result.summary?.errors;
    }

    /** One renderer for the transcript, Tasks and Terminal. Use text nodes for project output. */
    renderChecks(parent, result) {
        for (let check of result.checks || []) {
            let summary = createDiv('', 'fw-bold text-break');
            summary.textContent = [check.name, check.command, check.error || (translate('exit') + ' ' + (check.exitCode ?? '?'))].filter(Boolean).join(' / ');
            parent.appendChild(summary);
            for (let diagnostic of check.diagnostics || []) {
                let row = createDiv('', 'text-break');
                let location = [diagnostic.file, diagnostic.line, diagnostic.column].filter(Boolean).join(':');
                if (this.isCode && diagnostic.file) {
                    this.action(row, location, () => this.reveal(diagnostic.file, diagnostic.line));
                }
                else {
                    row.textContent = location;
                }
                row.append(' ' + diagnostic.severity + ' ' + diagnostic.message);
                parent.appendChild(row);
            }
            if (check.diagnosticsTruncated) {
                parent.append(translate('Only the first diagnostics are shown.'));
            }
            if (check.output) {
                let raw = document.createElement('pre');
                raw.textContent = check.output;
                parent.appendChild(raw);
            }
        }
    }

    /** Keep nested runs attached to their parent, including pending approvals. */
    renderAgents(body) {
        let { kids } = llmaSessions.split(LLMAState.threads);
        let sessions = llmaSessions.descendants({ id: LLMAState.activeThreadId }, kids);
        if (!sessions.length) {
            return;
        }
        let group = createDiv('', 'p-2 border-bottom llma-agent-list');
        let heading = document.createElement('strong');
        heading.textContent = translate('Agents') + ' (' + sessions.length + ')';
        group.appendChild(heading);
        for (let session of sessions) {
            let row = createDiv('', 'd-flex flex-wrap gap-1 align-items-center py-1');
            let title = createDiv('', 'flex-grow-1 text-break');
            title.textContent = (session.title || session.id) + ' - ' + llmaSessions.label(session.sessionStatus);
            row.appendChild(title);
            this.action(row, session.sessionStatus == 'awaiting_approval' ? 'Review' : 'Open', () => llmaSwitchThread(session.id));
            if (llmaSessions.isActive(session.sessionStatus)) {
                this.action(row, 'Stop', () => llmaSessions.stop(session.id));
            }
            group.appendChild(row);
        }
        body.prepend(group);
    }

    /** Reading Git status or log after a check does not invalidate it. */
    mayChangeFiles(call) {
        if (call.name != 'code_git') {
            return ['code_write', 'code_edit', 'code_bash'].includes(call.name);
        }
        let args = call.arguments;
        if (typeof args == 'string') {
            try {
                args = JSON.parse(args);
            }
            catch {
                return true;
            }
        }
        return !['status', 'diff', 'log', 'show'].includes(args?.action) && (args?.action != 'branch' || !!args.name || args.delete);
    }

    /** Show what was actually checked and flag later edits in this conversation. */
    renderVerification(body) {
        let stale = !!this.reverted;
        for (let i = LLMAState.messages.length - 1; i >= 0; i--) {
            let calls = LLMAState.messages[i].toolCalls || [];
            for (let j = calls.length - 1; j >= 0; j--) {
                let call = calls[j];
                if (call.name == 'code_check' && call.result) {
                    stale ||= !!call.checkStale;
                    let block = createDiv('', 'p-2 border-bottom llma-verification');
                    let title = document.createElement('strong');
                    title.textContent = translate(stale ? 'Earlier checks - run again after changes' : this.checksPassed(call.result) ? 'Last checks passed' : 'Last checks failed or incomplete');
                    block.appendChild(title);
                    if (call.result.error) {
                        block.append(' ' + call.result.error);
                    }
                    this.renderChecks(block, call.result);
                    body.prepend(block);
                    return;
                }
                if (this.mayChangeFiles(call) && !call.result?.denied) {
                    stale = true;
                }
            }
        }
    }

    /** The Tasks tab: the chat's task list, with a badge for each status. */
    renderTasks() {
        let body = document.getElementById('llma-code-body');
        if (!body) {
            return;
        }
        if (this.todos.length == 0) {
            body.innerHTML = `<div class="text-muted p-2">${translate('No tasks yet. When the assistant plans a job with several steps, its task list shows here.')}</div>`;
            return;
        }
        let badges = { completed: ['text-bg-success', translate('done')], in_progress: ['text-bg-primary', translate('working')], pending: ['text-bg-secondary', translate('to do')] };
        let rows = this.todos.map(todo => {
            let [style, label] = badges[todo.status] || badges.pending;
            return `<li class="list-group-item bg-transparent d-flex align-items-start gap-2 llma-code-todo" data-status="${llmaEscapeHtml(todo.status)}">`
                + `<span class="badge ${style} mt-1">${label}</span><span class="flex-grow-1${todo.status == 'completed' ? ' text-decoration-line-through text-muted' : ''}">${llmaEscapeHtml(todo.content)}</span></li>`;
        }).join('');
        body.innerHTML = `<ul class="list-group list-group-flush">${rows}</ul>`;
    }

    /** The Files tab: the folder tree and, under it, the file being viewed. */
    async renderFiles() {
        let body = document.getElementById('llma-code-body');
        if (!body) {
            return;
        }
        if (!LLMAState.activeThreadId) {
            body.innerHTML = `<div class="text-muted p-2">${translate('Send a message to start the session. Browse workspace files here. Use Ask to review proposed edits and Changes to inspect them afterward.')}</div>`;
            return;
        }
        if (!this.scopeToken) {
            body.innerHTML = `<div class="text-muted p-2">${translate('Confirm this chat’s workspace to view its files.')}</div>`;
            return;
        }
        body.innerHTML = '<div class="llma-code-instructions"></div><input type="search" class="form-control form-control-sm llma-filter" /><div class="llma-file-status text-muted small px-2" role="status"></div><div class="llma-code-tree"></div><div class="llma-code-viewer"></div>';
        let filter = body.querySelector('.llma-filter');
        filter.placeholder = translate('Filter files or press Enter to search this workspace');
        filter.setAttribute('aria-label', filter.placeholder);
        filter.value = this.fileFilter || '';
        filter.oninput = () => {
            this.fileFilter = filter.value;
            if (this.searchResults) {
                this.searchResults = null;
                this.drawTree();
            }
            this.filterTree();
        };
        filter.onkeydown = async event => {
            if (event.key != 'Enter' || !filter.value.trim() || event.isComposing) {
                return;
            }
            event.preventDefault();
            let search = filter.value.trim();
            let version = ++this.treeVersion;
            let result = await llmaUserAction(() => llmaRequest('LLMAssistantListWorkspaceFiles', { threadId: LLMAState.activeThreadId, search, expectedWorkspace: this.workspaceId || 'user:default', expectedScope: this.scopeToken }), translate('Could not search the workspace'));
            if (result && version == this.treeVersion && filter.isConnected && filter.value.trim() == search) {
                this.searchResults = result;
                this.drawTree();
            }
        };
        await this.drawTree();
        if (!filter.isConnected) {
            return;
        }
        this.drawInstructionsButton();
        this.drawViewer();
    }

    /** Offers starter agent instructions above the tree: an AGENTS.md when the workspace has no instructions file, else a local file beside the project's own. */
    drawInstructionsButton() {
        let holder = document.querySelector('#llma-code-body .llma-code-instructions');
        let top = this.listings.get('');
        if (!holder || !top) {
            return;
        }
        let names = top.entries.map(e => e.name);
        let hasProjectFile = names.includes('AGENTS.md') || names.includes('CLAUDE.md');
        let label = hasProjectFile ? translate('Add local agent instructions') : translate('Add AGENTS.md');
        let title = hasProjectFile
            ? translate('Writes .llma/AGENTS.local.md with SwarmUI agent instructions; the project\'s own file is left as it is')
            : translate('Writes an AGENTS.md with SwarmUI agent instructions, which the assistant follows in this workspace');
        holder.innerHTML = `<button type="button" class="basic-button llma-code-add-instructions" title="${llmaEscapeHtml(title)}">${llmaEscapeHtml(label)}</button>`;
        holder.querySelector('button').addEventListener('click', () => this.addInstructions());
    }

    /** Writes starter agent instructions into the chat's workspace, then shows the tree again. */
    async addInstructions() {
        let reply = await llmaUserAction(() => llmaRequest('LLMAssistantAddWorkspaceInstructions', { threadId: LLMAState.activeThreadId, template: 'swarmui', expectedWorkspace: this.workspaceId || 'user:default', expectedScope: this.scopeToken }), translate('Could not add the instructions'));
        if (!reply) {
            return;
        }
        this.listings.clear();
        if (reply.path.includes('/')) {
            this.openFolders.add(reply.path.substring(0, reply.path.lastIndexOf('/')));
        }
        await this.renderFiles();
        await this.onEntry(reply.path, 'file');
    }

    /** Loads (and caches) one folder's listing. Returns its entries, or null when it could not be listed. */
    async listing(path) {
        if (this.listings.has(path)) {
            return this.listings.get(path);
        }
        let version = this.scopeVersion;
        let reply = await llmaUserAction(() => llmaRequest('LLMAssistantListWorkspaceFiles', { threadId: LLMAState.activeThreadId, path: path, expectedWorkspace: this.workspaceId || 'user:default', expectedScope: this.scopeToken }), translate('Could not list the folder'));
        if (!reply || version != this.scopeVersion) {
            return null;
        }
        this.listings.set(path, reply);
        return reply;
    }

    /** Limit the visible list without recursively scanning the workspace. */
    filterTree() {
        let query = this.fileFilter?.trim().toLowerCase() || '';
        let rows = document.querySelectorAll('#llma-code-body .llma-code-entry');
        let visible = 0;
        for (let row of rows) {
            let match = row.dataset.path.toLowerCase().includes(query);
            row.classList.toggle('d-none', !match);
            if (match) {
                visible++;
            }
        }
        let status = document.querySelector('#llma-code-body .llma-file-status');
        if (status) {
            status.textContent = query && !this.searchResults && rows.length && !visible
                ? translate('No matches in open folders. Press Enter to search the entire workspace.') : '';
        }
    }

    /** Draws the tree from the top, opening the folders that are open. */
    async drawTree() {
        let tree = document.querySelector('#llma-code-body .llma-code-tree');
        if (!tree) {
            return;
        }
        let version = ++this.treeVersion;
        let html = await this.treeHtml('', 0);
        if (version != this.treeVersion || !tree.isConnected) {
            return;
        }
        let focused = tree.contains(document.activeElement) ? document.activeElement.dataset.path : null;
        tree.innerHTML = html == '' ? `<div class="text-muted p-2">${translate('The workspace is empty. Ask the assistant to create a file, then review the edit in Changes.')}</div>` : `<ul class="list-group list-group-flush" role="group" aria-label="${translate('Files')}">${html}</ul>`;
        if (this.searchResults && !html) {
            tree.textContent = translate('No matching files.');
        }
        if (this.searchResults?.truncated) {
            tree.append(translate('Search limit reached. Results may be incomplete.'));
        }
        this.filterTree();
        for (let row of tree.querySelectorAll('.llma-code-entry')) {
            // Opening a folder or a file redraws the tree: the keyboard stays on the row it was on.
            if (focused && row.dataset.path == focused) {
                row.focus();
            }
            row.addEventListener('click', () => this.onEntry(row.dataset.path, row.dataset.type));
            row.addEventListener('keydown', event => {
                if (event.key == 'Enter' || event.key == ' ') {
                    event.preventDefault();
                    this.onEntry(row.dataset.path, row.dataset.type);
                }
            });
        }
    }

    /** The rows of one folder (and of its open subfolders), as HTML. */
    async treeHtml(path, depth) {
        let listing = this.searchResults || await this.listing(path);
        if (!listing) {
            return '<li class="list-group-item text-muted" role="status">' + translate('Could not list the folder') + '</li>';
        }
        let html = '';
        for (let entry of listing.entries) {
            let full = path == '' ? entry.name : `${path}/${entry.name}`;
            let isDir = entry.type == 'dir';
            let isOpen = isDir && this.openFolders.has(full);
            let current = this.viewing && this.viewing.path == full ? ' active' : '';
            html += `<li class="list-group-item list-group-item-action bg-transparent py-1 llma-code-entry${current}" data-path="${llmaEscapeHtml(full)}" data-type="${entry.type}" style="padding-left:${0.5 + depth * 1}rem" role="button" tabindex="0"${isDir ? ` aria-expanded="${isOpen}"` : ''}>`
                + `${isDir ? (isOpen ? '&#9662; ' : '&#9656; ') : '&nbsp;&nbsp; '}${llmaEscapeHtml(entry.name)}${isDir ? '/' : ''}</li>`;
            if (isOpen && !this.searchResults) {
                html += await this.treeHtml(full, depth + 1);
            }
        }
        if (listing.truncated) {
            html += `<li class="list-group-item bg-transparent text-muted small" role="presentation">${translate('Only the first entries are shown.')}</li>`;
        }
        return html;
    }

    /** A row was clicked: a folder opens or closes, a file opens in the viewer. */
    async onEntry(path, type) {
        if (type == 'dir') {
            if (this.openFolders.has(path)) {
                this.openFolders.delete(path);
            }
            else {
                this.openFolders.add(path);
            }
            await this.drawTree();
            return;
        }
        await this.openFile(path, 1);
    }

    /** Reads a range of a file into the viewer. */
    async openFile(path, offset) {
        let version = ++this.readVersion;
        let reply = await llmaUserAction(() => llmaRequest('LLMAssistantReadWorkspaceFile', { threadId: LLMAState.activeThreadId, path: path, offset: offset, limit: 2000, expectedWorkspace: this.workspaceId || 'user:default', expectedScope: this.scopeToken }), translate('Could not read the file'));
        if (!reply || version != this.readVersion) {
            return;
        }
        this.viewing = reply;
        this.previewing = false;
        this.drawViewer();
        await this.drawTree();
    }

    /** Use Swarm buttons for small panel actions. */
    action(parent, label, handler) {
        let button = document.createElement('button');
        button.type = 'button';
        button.className = 'basic-button';
        button.textContent = translate(label);
        button.onclick = handler;
        parent.appendChild(button);
        return button;
    }

    /** Keep the same wrap preference while paging. */
    applyWrap(pre, button) {
        pre.style.whiteSpace = this.wrap ? 'pre-wrap' : 'pre';
        button.setAttribute('aria-pressed', !!this.wrap);
    }

    /** Report browser clipboard failures. */
    async copy(text) {
        if (!await llmaWriteClipboard(text)) {
            llmaShowToast(translate('Could not copy to clipboard.'), 'error');
        }
        else {
            llmaShowToast(translate('Copied.'), 'success');
        }
    }

    /** Insert an explicit path at the caret. This sends nothing until the user submits. */
    reference(path) {
        let input = document.getElementById('llma-input');
        input.setRangeText('@' + JSON.stringify(path) + ' ', input.selectionStart, input.selectionEnd, 'end');
        input.dispatchEvent(new Event('input', { bubbles: true }));
        if (window.innerWidth <= 1050) {
            document.getElementById('llma-asst-panel').classList.remove('panel-open');
        }
        input.focus();
    }

    /** Draws the file viewer under the tree: its name, a close button, and numbered lines. */
    drawViewer() {
        let viewer = document.querySelector('#llma-code-body .llma-code-viewer');
        if (!viewer) {
            return;
        }
        if (!this.viewing) {
            viewer.innerHTML = '';
            return;
        }
        let file = this.viewing;
        if (this.previewing && /\.html?$/i.test(file.path)) {
            this.drawPreview(viewer, file);
            return;
        }
        let lines = file.content.replace(/\n$/, '').split('\n');
        let numbered = lines.map((line, i) => `${String(file.startLine + i).padStart(4, ' ')}  ${line}`).join('\n');
        let more = file.truncated ? `<button type="button" class="basic-button llma-code-more">${translate('Show the next lines')}</button>` : '';
        let preview = /\.html?$/i.test(file.path) ? `<button type="button" class="basic-button llma-code-preview">${translate('Preview')}</button>` : '';
        viewer.innerHTML = `<div class="d-flex align-items-center gap-2 border-top border-bottom py-1 px-2"><b class="flex-grow-1 text-truncate llma-code-viewer-name">${llmaEscapeHtml(file.path)}</b>`
            + `<span class="text-muted small">${file.startLine}-${file.endLine} / ${file.totalLines}</span>${preview}`
            + `<button type="button" class="btn-close llma-code-close" aria-label="${translate('Close')}"></button></div>`
            + `<div class="d-flex gap-1 p-1 flex-wrap"><input type="number" class="form-control form-control-sm w-25" aria-label="${translate('Line')}" min="1" max="${file.totalLines}" value="${file.startLine}"></div>`
            + `<pre class="llma-code-file" tabindex="0"></pre>${more}`;
        let line = viewer.querySelector('input');
        let jump = () => {
            line.required = true;
            if (line.reportValidity()) {
                this.openFile(file.path, line.valueAsNumber);
            }
        };
        line.onkeydown = event => {
            if (event.key == 'Enter') {
                jump();
            }
        };
        this.action(line.parentElement, 'Go', jump);
        let pre = viewer.querySelector('pre');
        let wrap = this.action(line.parentElement, 'Wrap', () => {
            this.wrap = !this.wrap;
            this.applyWrap(pre, wrap);
        });
        this.applyWrap(pre, wrap);
        this.action(line.parentElement, 'Copy path', () => this.copy(file.path));
        this.action(line.parentElement, 'Reference', () => this.reference(file.path + ':' + file.startLine));
        viewer.querySelector('.llma-code-file').textContent = numbered;
        viewer.querySelector('.llma-code-close').addEventListener('click', () => {
            this.readVersion++;
            this.viewing = null;
            this.previewing = false;
            this.renderFiles();
        });
        viewer.querySelector('.llma-code-more')?.addEventListener('click', () => this.openFile(file.path, file.endLine + 1));
        viewer.querySelector('.llma-code-preview')?.addEventListener('click', () => this.togglePreview());
    }

    /** Switches the viewer between the file's text and its rendered preview (HTML files only). */
    async togglePreview() {
        if (!this.previewing) {
            // The preview wants the whole file, not just the lines the viewer happened to load.
            let reply = await llmaUserAction(() => llmaRequest('LLMAssistantReadWorkspaceFile', { threadId: LLMAState.activeThreadId, path: this.viewing.path, offset: 1, limit: 5000, expectedWorkspace: this.workspaceId || 'user:default', expectedScope: this.scopeToken }), translate('Could not read the file'));
            if (reply?.success) {
                this.viewing = reply;
            }
        }
        this.previewing = !this.previewing;
        this.drawViewer();
    }

    /** The rendered view of an HTML file: a sandboxed frame. <c>sandbox</c> without <c>allow-same-origin</c> gives the page an opaque
    origin — no cookies, no access to SwarmUI's page or its requests; scripts may run inside it (allow-scripts) so a prototype behaves. */
    drawPreview(viewer, file) {
        viewer.innerHTML = `<div class="d-flex align-items-center gap-2 border-top border-bottom py-1 px-2"><b class="flex-grow-1 text-truncate llma-code-viewer-name">${llmaEscapeHtml(file.path)}</b>`
            + (file.truncated ? `<span class="text-muted small">${translate('Only the first part is previewed.')}</span>` : '')
            + `<button type="button" class="basic-button llma-code-preview">${translate('Source')}</button>`
            + `<button type="button" class="btn-close llma-code-close" aria-label="${translate('Close')}"></button></div>`
            + `<iframe class="llma-code-preview-frame" sandbox="allow-scripts" title="${llmaEscapeHtml(file.path)}"></iframe>`;
        viewer.querySelector('.llma-code-preview-frame').srcdoc = file.content;
        viewer.querySelector('.llma-code-preview').addEventListener('click', () => this.togglePreview());
        viewer.querySelector('.llma-code-close').addEventListener('click', () => {
            this.viewing = null;
            this.previewing = false;
            this.renderFiles();
        });
    }

    // ---- turns --------------------------------------------------------------------------------------------

    /** A tool finished during a reply: the task list updates at once; a change marks the tree stale. */
    onToolResult(toolResult) {
        let name = toolResult?.name || '';
        let result = toolResult?.result || {};
        if (name == 'code_check') {
            this.reverted = false;
        }
        if (name == 'code_todo' && result.success && Array.isArray(result.todos)) {
            this.todos = result.todos;
            if (this.isCode) {
                this.renderPanel();
            }
        }
        if (['code_write', 'code_edit', 'code_bash', 'code_check', 'code_git'].includes(name)) {
            this.dirty = true;
        }
        if (['code_bash', 'code_check'].includes(name) && this.isCode && this.tab == 'terminal') {
            // The command ended: its row gets its status.
            this.renderTerminal();
        }
    }

    /** A reply ended: the tree catches up with what the assistant changed, and a plan made in Plan mode offers to be accepted. */
    onTurnFinished() {
        if (!this.isCode) {
            return;
        }
        if (this.tab == 'tasks') {
            this.renderPanel();
        }
        if (this.dirty) {
            this.searchResults = null;
            this.dirty = false;
            this.listings.clear();
            if (this.tab == 'files') {
                this.renderFiles();
            }
            this.refreshChanges();
        }
        let last = [...LLMAState.messages].reverse().find(m => m.role == 'assistant');
        let planned = LLMAState.approvalMode == 'plan' && last && ((last.content || '').trim() != '' || (last.toolCalls || []).length > 0);
        document.getElementById('llma-plan-card').style.display = planned ? '' : 'none';
    }

    /** Hides the plan card. */
    hidePlanCard() {
        let card = document.getElementById('llma-plan-card');
        if (card) {
            card.style.display = 'none';
        }
    }

    /** Accepts the plan: from here changes ask first, and the assistant is told to go ahead. */
    acceptPlan() {
        this.hidePlanCard();
        llmaSetApprovalMode('ask', true);
        let input = document.getElementById('llma-input');
        if (input) {
            input.value = translate('The plan is accepted. Carry it out.');
            llmaSendMessage();
        }
    }
}

llmaCodeMode = new LLMACodeMode();
