/** User-owned sidebar groups and the accessible alternatives to dragging chats. */
class LLMAChatGroups {
    constructor() {
        this.data = { groups: [], ungrouped: { chat: [], code: [] } };
        this.loaded = false;
        this.failed = false;
        this.collapsed = new Set();
        this.editors = new Map();
        this.confirmDelete = null;
        this.menu = null;
        this.dragged = null;
        this.focusEditor = false;
        this.tail = Promise.resolve();
        this.version = 0;
        this.uiVersion = 0;
    }

    /** Load only the current user's organization; chat content remains in the thread store. */
    async load({ notify = false } = {}) {
        let version = this.version;
        try {
            let reply = await llmaRequest('LLMAssistantGetChatOrganization', {});
            if (version != this.version) return;
            if (!reply?.success || !reply.organization) throw new Error(reply?.error || 'Could not load groups');
            this.data = reply.organization;
            this.loaded = true;
            this.failed = false;
        }
        catch (error) {
            if (version != this.version) return;
            this.failed = true;
            this.loaded = false;
            console.error('[LLMAssistant] Could not load chat groups:', error);
            if (notify) llmaShowToast(llmaShortError(error) || translate('Could not load folders.'), 'error');
        }
        llmaRenderThreadList(LLMAState.threads);
    }

    /** Send one intent at a time, applying only authoritative server results. */
    change(intent, { notify = true } = {}) {
        this.version++;
        let uiVersion = this.uiVersion;
        let actionMode = this.mode();
        let submittedEditor = ['createGroup', 'createGroupFromChats', 'renameGroup'].includes(intent.action) ? this.editor : null;
        let submittedName = submittedEditor?.name;
        let origin = document.activeElement;
        this.tail = this.tail.catch(() => {}).then(async () => {
            try {
                let reply = await llmaRequest('LLMAssistantOrganizeChats', intent);
                if (!reply?.success || !reply.organization) throw new Error(reply?.error || 'Could not organize chats');
                this.data = reply.organization;
                this.loaded = true;
                this.failed = false;
                // A slow response must not close an editor or menu opened after this action began.
                if (submittedEditor && this.editors.get(actionMode) === submittedEditor && submittedEditor.name == submittedName) {
                    this.editors.delete(actionMode);
                }
                if (uiVersion == this.uiVersion && actionMode == this.mode()) {
                    this.confirmDelete = null;
                    this.menu = null;
                }
                let restoreFocus = origin && origin.isConnected && document.activeElement === origin && actionMode == this.mode();
                llmaRenderThreadList(LLMAState.threads);
                if (restoreFocus) {
                    if (['moveChat', 'joinChatGroup'].includes(intent.action)) {
                        Array.from(document.querySelectorAll('#llma-thread-list .llma-thread-item')).find(row => row.dataset.id == intent.threadId)
                            ?.querySelector('.llma-chat-organize-toggle')?.focus({ preventScroll: true });
                    }
                    else {
                        let id = ['createGroup', 'createGroupFromChats'].includes(intent.action) ? reply.groupId : intent.groupId;
                        let section = Array.from(document.querySelectorAll('#llma-thread-list .llma-custom-group')).find(el => el.dataset.groupId == id);
                        (section?.querySelector('.llma-custom-group-toggle') || document.getElementById('llma-group-new'))?.focus({ preventScroll: true });
                    }
                }
                if (notify) llmaShowToast(translate('Chat organization saved.'), 'info');
                return true;
            }
            catch (error) {
                if (notify) llmaShowToast(llmaShortError(error) || translate('Could not organize chats.'), 'error');
                return false;
            }
        });
        return this.tail;
    }

    /** The view being organized. Missing legacy modes are classified as chat. */
    mode() { return llmaCodeMode.mode == 'code' ? 'code' : 'chat'; }

    /** Keep an unfinished group name with the view where it was entered. */
    get editor() { return this.editors.get(this.mode()) || null; }
    set editor(value) {
        if (value) this.editors.set(this.mode(), value);
        else this.editors.delete(this.mode());
    }

    /** Group roots in saved order, adding new or unlisted chats by recency. */
    entries(roots) {
        let mode = this.mode();
        let groups = (this.data.groups || []).filter(g => g.mode == mode);
        let byId = new Map(roots.map(t => [t.id, t]));
        let used = new Set();
        let order = (ids) => {
            let found = [];
            for (let id of ids || []) {
                if (byId.has(id) && !used.has(id)) {
                    found.push(byId.get(id));
                    used.add(id);
                }
            }
            return found;
        };
        let entries = groups.map(g => ({ id: g.id, label: g.name, threads: order(g.threads) }));
        let loose = order(this.data.ungrouped?.[mode]);
        loose.push(...roots.filter(t => !used.has(t.id)));
        entries.push({ id: '', label: translate('Ungrouped'), threads: loose });
        // Pins remain visible at the top of their own group rather than being duplicated outside it.
        for (let entry of entries) {
            entry.threads = entry.threads.filter(t => t.pinned).concat(entry.threads.filter(t => !t.pinned));
        }
        return entries;
    }

    /** An inline form avoids native prompts and works with keyboard and touch. */
    editorHtml({ orphan = false, unavailable = false } = {}) {
        if (!this.editor) return '';
        let value = llmaEscapeHtml(this.editor.name || '');
        let pair = this.editor.pair;
        let description = unavailable ? `<span class="llma-folder-editor-hint">${translate('Folders could not be loaded. Copy the name if needed, then cancel or retry loading.')}</span>`
            : orphan ? `<span class="llma-folder-editor-hint">${translate('This folder is no longer available. Copy the name if needed, then cancel.')}</span>`
            : pair ? `<span class="llma-folder-editor-hint">${translate('Name a folder for these two chats')}</span>` : '';
        return `<form class="llma-group-editor">${description}<label class="visually-hidden" for="llma-group-name">${translate('Folder name')}</label>`
            + `<input id="llma-group-name" aria-label="${translate('Folder name')}" maxlength="80" required value="${value}">`
            + `<button type="submit" class="basic-button"${orphan || unavailable ? ' disabled' : ''}>${translate('Save folder')}</button>`
            + (unavailable ? `<button type="button" class="llma-group-retry">${translate('Retry loading folders')}</button>` : '')
            + `<button type="button" class="llma-group-cancel">${translate('Cancel')}</button></form>`;
    }

    /** Render the group header, including controls that do not require dragging. */
    headerHtml(entry, index, total) {
        let id = llmaEscapeHtml(entry.id);
        let label = llmaEscapeHtml(entry.label);
        let collapsed = this.collapsed.has(entry.id || `${this.mode()}:ungrouped`);
        let controls = entry.id && !llmaThreadSelectMode
            ? `<span class="llma-group-actions"><button type="button" data-action="up" aria-label="${llmaEscapeHtml(translate('Move folder up') + ' ' + entry.label)}" ${index == 0 ? 'disabled' : ''}>↑</button>`
                + `<button type="button" data-action="down" aria-label="${llmaEscapeHtml(translate('Move folder down') + ' ' + entry.label)}" ${index >= total - 1 ? 'disabled' : ''}>↓</button>`
                + `<button type="button" data-action="rename" aria-label="${llmaEscapeHtml(translate('Rename folder') + ' ' + entry.label)}">✎</button>`
                + `<button type="button" data-action="delete" aria-label="${llmaEscapeHtml(translate('Delete folder') + ' ' + entry.label)}">×</button></span>` : '';
        let kind = entry.id ? translate('folder') : translate('no group');
        let display = entry.id ? `<svg class="llma-folder-icon" aria-hidden="true" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.5"><path d="M3 6a2 2 0 0 1 2-2h5l2 2h7a2 2 0 0 1 2 2v10a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2z"/></svg><span>${label}</span>` : `<span>${label}</span><small>(${llmaEscapeHtml(kind)})</small>`;
        let heading = `<div class="llma-custom-group-header"><button type="button" class="llma-custom-group-toggle" aria-expanded="${!collapsed}" aria-label="${llmaEscapeHtml(translate(collapsed ? 'Expand folder' : 'Collapse folder') + ' ' + entry.label + ' (' + kind + ')')}">${collapsed ? '▸' : '▾'} ${display} <small>${entry.threads.length}</small></button>${controls}</div>`;
        if (this.editor?.id == entry.id && entry.id) heading += this.editorHtml();
        if (this.confirmDelete == entry.id && entry.id) {
            heading += `<div class="llma-group-confirm">${translate('Delete this folder? Its chats will move out of the folder.')}`
                + `<button type="button" data-confirm="delete">${translate('Delete folder')}</button><button type="button" data-confirm="cancel">${translate('Cancel')}</button></div>`;
        }
        return `<section class="llma-custom-group${collapsed ? ' collapsed' : ''}" data-group-id="${id}">${heading}`;
    }

    /** Menu offers a keyboard/touch destination and an ordered position without dragging. */
    menuHtml(thread, entries) {
        if (this.menu != thread.id || llmaThreadSelectMode) return '';
        let group = entries.find(e => e.threads.some(t => t.id == thread.id));
        let options = entries.map(e => `<option value="${llmaEscapeHtml(e.id)}"${e.id == group?.id ? ' selected' : ''}>${llmaEscapeHtml(e.id ? `${translate('Folder')}: ${e.label}` : e.label)}</option>`).join('');
        let index = group?.threads.findIndex(t => t.id == thread.id) ?? -1;
        let upBlocked = index <= 0 || !!group?.threads[index - 1]?.pinned != !!thread.pinned;
        let downBlocked = !group || index < 0 || index >= group.threads.length - 1 || !!group.threads[index + 1]?.pinned != !!thread.pinned;
        let candidates = entries.find(e => !e.id)?.threads.filter(t => t.id != thread.id) || [];
        let pairOptions = candidates.map(t => `<option value="${llmaEscapeHtml(t.id)}">${llmaEscapeHtml(t.title || translate('Untitled'))}</option>`).join('');
        return `<div class="llma-chat-organize" data-id="${llmaEscapeHtml(thread.id)}"><label>${translate('Move to folder')}`
            + `<select aria-label="${llmaEscapeHtml(translate('Move to folder') + ' ' + (thread.title || translate('Untitled')))}">${options}</select></label>`
            + `<button type="button" data-action="up" aria-label="${llmaEscapeHtml(translate('Move chat up') + ' ' + (thread.title || translate('Untitled')))}" ${upBlocked ? 'disabled' : ''}>↑</button>`
            + `<button type="button" data-action="down" aria-label="${llmaEscapeHtml(translate('Move chat down') + ' ' + (thread.title || translate('Untitled')))}" ${downBlocked ? 'disabled' : ''}>↓</button>`
            + (pairOptions ? `<label class="llma-folder-pair">${translate('Create folder with')}<select class="llma-folder-pair-select" aria-label="${llmaEscapeHtml(translate('Create folder with'))}">${pairOptions}</select><button type="button" data-action="create-folder">${translate('Create folder')}</button></label>` : '')
            + (llmaCodeMode.canUse ? `<button type="button" data-action="convert" class="llma-chat-convert">${translate(this.mode() == 'chat' ? 'Move to Code' : 'Move to Chat')}</button>` : '') + '</div>';
    }

    /** Name a new folder before atomically grouping the dragged and destination chats. */
    createWith(threadId, targetThreadId, sourceGroupId) {
        if (!threadId || !targetThreadId || threadId == targetThreadId) return;
        if (this.refuseEditor()) return;
        this.editor = { id: '', name: '', pair: { threadId, targetThreadId, sourceGroupId: sourceGroupId || null, targetGroupId: null } };
        this.menu = null;
        this.focusEditor = true;
        this.uiVersion++;
        llmaRenderThreadList(LLMAState.threads);
    }

    /** Never replace a partially entered name or an editor whose save is in flight. */
    refuseEditor() {
        if (!this.editor) return false;
        llmaShowToast(translate('Save or cancel the folder you are editing first.'), 'info');
        document.getElementById('llma-group-name')?.focus();
        return true;
    }

    /** Send a group assignment or insertion before another root chat. */
    move(threadId, groupId, beforeThreadId = null, { drag = false } = {}) {
        if (!threadId || threadId == beforeThreadId) return;
        let source = LLMAState.threads.find(t => t.id == threadId);
        let before = LLMAState.threads.find(t => t.id == beforeThreadId);
        let entries = this.entries(LLMAState.threads.filter(t => llmaCodeMode.matchesMode(t) && !t.parentThreadId));
        let target = entries.find(e => e.id == (groupId || ''));
        let sourceGroup = entries.find(e => e.threads.some(t => t.id == threadId));
        let crossGroup = sourceGroup && target && sourceGroup.id != target.id;
        if (crossGroup && drag && ((before && !!before.pinned != !!source?.pinned) || (!before && source?.pinned))) {
            // A group move still works across the pinned boundary; insert at that boundary.
            beforeThreadId = target.threads.find(t => !t.pinned)?.id || null;
        }
        else if ((before && !!before.pinned != !!source?.pinned) || (drag && !before && source?.pinned && target?.threads.some(t => !t.pinned))) {
            llmaShowToast(translate('Pinned chats stay at the top of their folder.'), 'info');
            return;
        }
        this.collapsed.delete(groupId || `${this.mode()}:ungrouped`);
        this.change({ action: 'moveChat', threadId, mode: this.mode(), groupId: groupId || null, beforeThreadId });
    }

    /** Bind controls after the sidebar is redrawn. */
    bind(list, entries) {
        let form = list.querySelector('.llma-group-editor');
        if (form) {
            let input = form.querySelector('input');
            input.addEventListener('input', () => { if (this.editor) { this.editor.name = input.value; this.uiVersion++; } });
            form.addEventListener('submit', event => {
                event.preventDefault();
                if (!this.loaded) return;
                if (this.editor?.id && !(this.data.groups || []).some(group => group.id == this.editor.id && group.mode == this.mode())) return;
                let name = input.value.trim();
                if (!name) { input.focus(); return; }
                let intent = this.editor.pair ? { action: 'createGroupFromChats', mode: this.mode(), name, ...this.editor.pair }
                    : this.editor.id ? { action: 'renameGroup', groupId: this.editor.id, name } : { action: 'createGroup', mode: this.mode(), name };
                this.change(intent);
            });
            form.querySelector('.llma-group-retry')?.addEventListener('click', () => this.load({ notify: true }));
            form.querySelector('.llma-group-cancel').addEventListener('click', () => {
                let id = this.editor?.id;
                this.editor = null; this.uiVersion++; llmaRenderThreadList(LLMAState.threads);
                let section = Array.from(list.querySelectorAll('.llma-custom-group')).find(el => el.dataset.groupId == id);
                (section?.querySelector('.llma-custom-group-toggle') || document.getElementById('llma-group-new'))?.focus();
            });
            if (this.focusEditor) { input.focus(); this.focusEditor = false; }
        }
        for (let section of list.querySelectorAll('.llma-custom-group')) {
            let id = section.dataset.groupId;
            section.querySelector('.llma-custom-group-toggle')?.addEventListener('click', () => {
                let key = id || `${this.mode()}:ungrouped`;
                if (this.collapsed.has(key)) this.collapsed.delete(key); else this.collapsed.add(key);
                llmaRenderThreadList(LLMAState.threads);
            });
            for (let button of section.querySelectorAll('.llma-group-actions button')) {
                button.addEventListener('click', () => {
                    let group = (this.data.groups || []).find(g => g.id == id);
                    if (!group) return;
                    if (button.dataset.action == 'rename') {
                        if (this.refuseEditor()) return;
                        this.editor = { id, name: group.name }; this.focusEditor = true; this.uiVersion++;
                    }
                    else if (button.dataset.action == 'delete') {
                        if (this.refuseEditor()) return;
                        this.confirmDelete = id; this.uiVersion++;
                    }
                    else {
                        let groups = (this.data.groups || []).filter(g => g.mode == this.mode());
                        let index = groups.findIndex(g => g.id == id);
                        let before = button.dataset.action == 'up' ? groups[index - 1]?.id : groups[index + 2]?.id;
                        this.change({ action: 'moveGroup', groupId: id, beforeGroupId: before || null });
                        return;
                    }
                    llmaRenderThreadList(LLMAState.threads);
                });
            }
            section.querySelector('[data-confirm="delete"]')?.addEventListener('click', () => {
                if (!this.refuseEditor()) this.change({ action: 'deleteGroup', groupId: id });
            });
            section.querySelector('[data-confirm="cancel"]')?.addEventListener('click', () => {
                this.confirmDelete = null; this.uiVersion++; llmaRenderThreadList(LLMAState.threads);
                Array.from(list.querySelectorAll('.llma-custom-group')).find(el => el.dataset.groupId == id)?.querySelector('.llma-custom-group-toggle')?.focus();
            });
            section.addEventListener('dragover', event => {
                if (!this.dragged) return;
                event.preventDefault();
                list.querySelectorAll('.drag-over, .drop-before, .drop-after, .drop-into').forEach(el => el.classList.remove('drag-over', 'drop-before', 'drop-after', 'drop-into'));
                let row = event.target.closest('.llma-thread-item[data-depth="0"][draggable="true"]');
                if (row && row.dataset.id != this.dragged) {
                    let rect = row.getBoundingClientRect();
                    let fraction = (event.clientY - rect.top) / rect.height;
                    row.classList.add(fraction < .25 ? 'drop-before' : fraction > .75 ? 'drop-after' : 'drop-into');
                    row.dataset.dropHint = translate(id ? 'Move to folder' : 'Create folder');
                }
                else if (!row) section.classList.add('drag-over');
            });
            section.addEventListener('dragleave', event => {
                if (!section.contains(event.relatedTarget)) {
                    section.classList.remove('drag-over');
                    section.querySelectorAll('.drop-before, .drop-after, .drop-into').forEach(el => el.classList.remove('drop-before', 'drop-after', 'drop-into'));
                }
            });
            section.addEventListener('drop', event => {
                if (!this.dragged) return;
                event.preventDefault();
                event.stopPropagation();
                let row = event.target.closest('.llma-thread-item[data-depth="0"][draggable="true"]');
                let dragged = this.dragged;
                this.dragged = null;
                list.classList.remove('dragging-chats');
                section.classList.remove('drag-over');
                if (!row) { this.move(dragged, id, null, { drag: true }); return; }
                let targetId = row.dataset.id;
                if (targetId == dragged) return;
                let rect = row.getBoundingClientRect();
                let fraction = (event.clientY - rect.top) / rect.height;
                row.classList.remove('drop-before', 'drop-after', 'drop-into');
                let sourceGroup = entries.find(e => e.threads.some(t => t.id == dragged));
                if (fraction >= .25 && fraction <= .75) {
                    if (id) {
                        if (sourceGroup?.id != id) {
                            this.collapsed.delete(id);
                            this.change({ action: 'joinChatGroup', mode: this.mode(), threadId: dragged, targetThreadId: targetId,
                                sourceGroupId: sourceGroup?.id || null, targetGroupId: id });
                        }
                        else llmaShowToast(translate('These chats are already in this folder. Drop near an edge to reorder.'), 'info');
                    }
                    else this.createWith(dragged, targetId, sourceGroup?.id);
                    return;
                }
                let target = entries.find(e => e.id == id);
                let ordered = (target?.threads || []).filter(t => t.id != dragged);
                let index = ordered.findIndex(t => t.id == targetId);
                let before = fraction < .25 ? targetId : ordered[index + 1]?.id || null;
                this.move(dragged, id, before, { drag: true });
            });
        }
        for (let row of list.querySelectorAll('.llma-thread-item[draggable="true"]')) {
            row.addEventListener('dragstart', event => {
                this.dragged = row.dataset.id;
                list.classList.add('dragging-chats');
                event.dataTransfer.effectAllowed = 'move';
                event.dataTransfer.setData('text/plain', row.dataset.id);
                row.classList.add('dragging');
            });
            row.addEventListener('dragend', () => { this.dragged = null; list.classList.remove('dragging-chats'); row.classList.remove('dragging'); list.querySelectorAll('.drag-over, .drop-before, .drop-after, .drop-into').forEach(el => el.classList.remove('drag-over', 'drop-before', 'drop-after', 'drop-into')); });
            row.querySelector('.llma-chat-organize-toggle')?.addEventListener('click', event => {
                event.stopPropagation();
                this.menu = this.menu == row.dataset.id ? null : row.dataset.id;
                this.uiVersion++;
                llmaRenderThreadList(LLMAState.threads);
            });
        }
        for (let menu of list.querySelectorAll('.llma-chat-organize')) {
            let id = menu.dataset.id;
            let current = entries.find(e => e.threads.some(t => t.id == id));
            menu.querySelector('select').addEventListener('change', event => this.move(id, event.target.value));
            for (let button of menu.querySelectorAll('button')) {
                button.addEventListener('click', () => {
                    if (button.dataset.action == 'create-folder') {
                        this.createWith(id, menu.querySelector('.llma-folder-pair-select').value, current?.id);
                        return;
                    }
                    if (button.dataset.action == 'convert') {
                        this.menu = null;
                        this.uiVersion++;
                        llmaRenderThreadList(LLMAState.threads);
                        llmaCodeMode.convertThread(id);
                        return;
                    }
                    let index = current.threads.findIndex(t => t.id == id);
                    let before = button.dataset.action == 'up' ? current.threads[index - 1]?.id : current.threads[index + 2]?.id;
                    this.move(id, current.id, before || null);
                });
            }
        }
    }
}
const llmaGroups = new LLMAChatGroups();
