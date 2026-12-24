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
            if (notify) llmaShowToast(llmaShortError(error) || translate('Could not load groups.'), 'error');
        }
        llmaRenderThreadList(LLMAState.threads);
    }

    /** Send one intent at a time, applying only authoritative server results. */
    change(intent, { notify = true } = {}) {
        this.version++;
        let uiVersion = this.uiVersion;
        let actionMode = this.mode();
        let submittedEditor = ['createGroup', 'renameGroup'].includes(intent.action) ? this.editor : null;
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
                    if (intent.action == 'moveChat') {
                        Array.from(document.querySelectorAll('#llma-thread-list .llma-thread-item')).find(row => row.dataset.id == intent.threadId)
                            ?.querySelector('.llma-chat-organize-toggle')?.focus({ preventScroll: true });
                    }
                    else {
                        let id = intent.action == 'createGroup' ? reply.groupId : intent.groupId;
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
    editorHtml() {
        if (!this.editor) return '';
        let value = llmaEscapeHtml(this.editor.name || '');
        return `<form class="llma-group-editor"><label class="visually-hidden" for="llma-group-name">${translate('Group name')}</label>`
            + `<input id="llma-group-name" aria-label="${translate('Group name')}" maxlength="80" required value="${value}">`
            + `<button type="submit" class="basic-button">${translate('Save group')}</button>`
            + `<button type="button" class="llma-group-cancel">${translate('Cancel')}</button></form>`;
    }

    /** Render the group header, including controls that do not require dragging. */
    headerHtml(entry, index, total) {
        let id = llmaEscapeHtml(entry.id);
        let label = llmaEscapeHtml(entry.label);
        let collapsed = this.collapsed.has(entry.id || `${this.mode()}:ungrouped`);
        let controls = entry.id && !llmaThreadSelectMode
            ? `<span class="llma-group-actions"><button type="button" data-action="up" aria-label="${llmaEscapeHtml(translate('Move group up') + ' ' + entry.label)}" ${index == 0 ? 'disabled' : ''}>↑</button>`
                + `<button type="button" data-action="down" aria-label="${llmaEscapeHtml(translate('Move group down') + ' ' + entry.label)}" ${index >= total - 1 ? 'disabled' : ''}>↓</button>`
                + `<button type="button" data-action="rename" aria-label="${llmaEscapeHtml(translate('Rename group') + ' ' + entry.label)}">✎</button>`
                + `<button type="button" data-action="delete" aria-label="${llmaEscapeHtml(translate('Delete group') + ' ' + entry.label)}">×</button></span>` : '';
        let kind = entry.id ? translate('custom group') : translate('no group');
        let display = entry.id ? `<span aria-hidden="true">▣</span><span>${label}</span>` : `<span>${label}</span><small>(${llmaEscapeHtml(kind)})</small>`;
        let heading = `<div class="llma-custom-group-header"><button type="button" class="llma-custom-group-toggle" aria-expanded="${!collapsed}" aria-label="${llmaEscapeHtml(translate(collapsed ? 'Expand group' : 'Collapse group') + ' ' + entry.label + ' (' + kind + ')')}">${collapsed ? '▸' : '▾'} ${display} <small>${entry.threads.length}</small></button>${controls}</div>`;
        if (this.editor?.id == entry.id && entry.id) heading += this.editorHtml();
        if (this.confirmDelete == entry.id && entry.id) {
            heading += `<div class="llma-group-confirm">${translate('Delete this group? Its chats will move to Ungrouped.')}`
                + `<button type="button" data-confirm="delete">${translate('Delete group')}</button><button type="button" data-confirm="cancel">${translate('Cancel')}</button></div>`;
        }
        return `<section class="llma-custom-group${collapsed ? ' collapsed' : ''}" data-group-id="${id}">${heading}`;
    }

    /** Menu offers a keyboard/touch destination and an ordered position without dragging. */
    menuHtml(thread, entries) {
        if (this.menu != thread.id || llmaThreadSelectMode) return '';
        let group = entries.find(e => e.threads.some(t => t.id == thread.id));
        let options = entries.map(e => `<option value="${llmaEscapeHtml(e.id)}"${e.id == group?.id ? ' selected' : ''}>${llmaEscapeHtml(e.id ? `${translate('Group')}: ${e.label}` : e.label)}</option>`).join('');
        let index = group?.threads.findIndex(t => t.id == thread.id) ?? -1;
        let upBlocked = index <= 0 || !!group?.threads[index - 1]?.pinned != !!thread.pinned;
        let downBlocked = !group || index < 0 || index >= group.threads.length - 1 || !!group.threads[index + 1]?.pinned != !!thread.pinned;
        return `<div class="llma-chat-organize" data-id="${llmaEscapeHtml(thread.id)}"><label>${translate('Move to group')}`
            + `<select aria-label="${llmaEscapeHtml(translate('Move to group') + ' ' + (thread.title || translate('Untitled')))}">${options}</select></label>`
            + `<button type="button" data-action="up" aria-label="${llmaEscapeHtml(translate('Move chat up') + ' ' + (thread.title || translate('Untitled')))}" ${upBlocked ? 'disabled' : ''}>↑</button>`
            + `<button type="button" data-action="down" aria-label="${llmaEscapeHtml(translate('Move chat down') + ' ' + (thread.title || translate('Untitled')))}" ${downBlocked ? 'disabled' : ''}>↓</button>`
            + (llmaCodeMode.canUse ? `<button type="button" data-action="convert" class="llma-chat-convert">${translate(this.mode() == 'chat' ? 'Move to Code' : 'Move to Chat')}</button>` : '') + '</div>';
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
            llmaShowToast(translate('Pinned chats stay at the top of their group.'), 'info');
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
                let name = input.value.trim();
                if (!name) { input.focus(); return; }
                this.change(this.editor.id ? { action: 'renameGroup', groupId: this.editor.id, name } : { action: 'createGroup', mode: this.mode(), name });
            });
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
                    if (button.dataset.action == 'rename') { this.editor = { id, name: group.name }; this.focusEditor = true; this.uiVersion++; }
                    else if (button.dataset.action == 'delete') { this.confirmDelete = id; this.uiVersion++; }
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
            section.querySelector('[data-confirm="delete"]')?.addEventListener('click', () => this.change({ action: 'deleteGroup', groupId: id }));
            section.querySelector('[data-confirm="cancel"]')?.addEventListener('click', () => {
                this.confirmDelete = null; this.uiVersion++; llmaRenderThreadList(LLMAState.threads);
                Array.from(list.querySelectorAll('.llma-custom-group')).find(el => el.dataset.groupId == id)?.querySelector('.llma-custom-group-toggle')?.focus();
            });
            section.addEventListener('dragover', event => { if (this.dragged) { event.preventDefault(); section.classList.add('drag-over'); } });
            section.addEventListener('dragleave', event => { if (!section.contains(event.relatedTarget)) section.classList.remove('drag-over'); });
            section.addEventListener('drop', event => {
                if (!this.dragged) return;
                event.preventDefault();
                event.stopPropagation();
                let row = event.target.closest('.llma-thread-item[data-depth="0"]');
                let dragged = this.dragged;
                this.dragged = null;
                section.classList.remove('drag-over');
                this.move(dragged, id, row?.dataset.id || null, { drag: true });
            });
        }
        for (let row of list.querySelectorAll('.llma-thread-item[draggable="true"]')) {
            row.addEventListener('dragstart', event => {
                this.dragged = row.dataset.id;
                event.dataTransfer.effectAllowed = 'move';
                event.dataTransfer.setData('text/plain', row.dataset.id);
                row.classList.add('dragging');
            });
            row.addEventListener('dragend', () => { this.dragged = null; row.classList.remove('dragging'); list.querySelectorAll('.drag-over').forEach(el => el.classList.remove('drag-over')); });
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
