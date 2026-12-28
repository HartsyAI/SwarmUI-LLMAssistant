/** Code projects are the workspaces already authorized for this user. */
class LLMACodeProjects {
    constructor() {
        this.collapsed = new Set();
        this.projects = [];
        this.loaded = false;
    }

    /** Load personal projects independently of the available workspace list. */
    async load() {
        if (!llmaCodeMode.canUse) { this.projects = []; this.loaded = false; return; }
        try {
            let result = await llmaRequest('LLMAssistantGetProjects', {});
            if (!result?.success || !Array.isArray(result.projects)) throw new Error(result?.error || translate('Could not load projects'));
            this.projects = result.projects;
            this.loaded = true;
        }
        catch (error) {
            this.loaded = false;
            llmaShowToast(llmaShortError(error) || translate('Could not load projects'), 'error');
        }
    }

    /** Include empty authorized workspaces and keep chats with unavailable roots visible. */
    entries(roots) {
        let projects = this.projects.map(project => ({ id: `project:${project.id}`, project, label: project.name, available: project.members.some(member => llmaCodeMode.workspaces.some(workspace => workspace.id == member.workspaceId)), threads: [] }));
        projects.push(...llmaCodeMode.workspaces.map(workspace => ({ id: `workspace:${workspace.id}`, workspaceId: workspace.id, label: workspace.label, available: true, threads: [] })));
        let byId = new Map(projects.map(project => [project.id, project]));
        for (let thread of roots) {
            let id = thread.projectId ? `project:${thread.projectId}` : `workspace:${thread.workspace || 'user:default'}`;
            let project = byId.get(id);
            if (!project) {
                let unavailable = thread.projectId || thread.workspace || 'user:default';
                project = { id, workspaceId: thread.projectId ? '' : unavailable, label: `${translate(thread.projectId ? 'Unavailable project' : 'Unavailable workspace')}: ${unavailable}`, available: false, threads: [] };
                projects.push(project);
                byId.set(id, project);
            }
            project.threads.push(thread);
        }
        return projects.filter(project => project.project || project.threads.length || !this.projects.some(saved => saved.members.some(member => member.workspaceId == project.workspaceId)));
    }

    /** Show creation actions only where Code mode has been granted. */
    actionsHtml() {
        if (!llmaCodeMode.canUse) return '';
        return `<div class="llma-project-actions"><button type="button" class="llma-project-create" ${this.loaded ? '' : 'disabled'}>+ ${translate('New project')}</button>`
            + (!this.loaded ? `<button type="button" class="llma-project-retry">${translate('Retry loading projects')}</button>` : '')
            + (llmaCodeMode.canManageRoots ? `<button type="button" class="llma-project-open">${translate('Open existing folder')}</button>` : '') + '</div>'
            + (llmaCodeMode.sharedOutputWorkspaces ? `<p class="llma-shared-output-warning small" role="note">${translate('User workspace folders are shared between Code users on this server. Do not treat their files as private.')}</p>` : '');
    }

    /** A project is a single workspace; selecting it never grants additional folder access. */
    headerHtml(project) {
        let id = llmaEscapeHtml(project.id);
        let label = llmaEscapeHtml(project.label);
        let expanded = !this.collapsed.has(project.id);
        let newChat = project.available && !llmaThreadSelectMode
            ? `<button type="button" class="llma-project-new" aria-label="${llmaEscapeHtml(translate('New chat in project') + ' ' + project.label)}" title="${llmaEscapeHtml(translate('New chat in project'))}">+</button>` : '';
        let edit = project.project && !llmaThreadSelectMode ? `<button type="button" class="llma-project-edit" aria-label="${llmaEscapeHtml(translate('Edit project') + ' ' + project.label)}" title="${llmaEscapeHtml(translate('Edit project'))}">⋯</button>` : '';
        let refresh = project.project && LLMAState.activeThreadId && llmaCodeMode.project?.id == project.project.id
            ? `<button type="button" class="llma-project-refresh" title="${llmaEscapeHtml(translate('Refresh this chat’s project'))}">↻</button>` : '';
        return `<section class="llma-project-section" data-project-key="${id}" data-workspace-id="${llmaEscapeHtml(project.workspaceId || '')}"><div class="llma-project-header">`
            + `<button type="button" class="llma-project-toggle" aria-expanded="${expanded}" title="${llmaEscapeHtml(translate(expanded ? 'Collapse project' : 'Expand project') + ' ' + project.label)}">`
            + `<span aria-hidden="true">${expanded ? '▾' : '▸'}</span> <svg class="llma-folder-icon" aria-hidden="true" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.5"><path d="M3 6a2 2 0 0 1 2-2h5l2 2h7a2 2 0 0 1 2 2v10a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2z"/></svg><span class="llma-project-name">${label}</span> <small>${project.threads.length}</small></button>${refresh}${edit}${newChat}</div>`;
    }

    /** Start a project draft only after the existing navigation safeguards succeed. */
    async start(workspaceId, project = null) {
        if (!llmaCodeMode.isCode || !llmaCodeMode.canUse || !llmaCodeMode.workspaces.some(workspace => workspace.id == workspaceId)) {
            llmaShowToast(translate('This project workspace is no longer available.'), 'error');
            return;
        }
        if (LLMAState.isGenerating || LLMAState.sendPreparing || llmaCodeMode.workspaceChanging || llmaCodeMode.creatingThread) {
            llmaShowToast(translate('Wait for the current operation to finish before starting a project chat.'), 'info');
            return;
        }
        if (llmaAttachmentReading() || LLMAState.attachedImage || llmaChatDocuments.waiting(null).length) {
            llmaShowToast(translate('Send or remove the attachment before starting a project chat.'), 'info');
            return;
        }
        let input = document.getElementById('llma-input');
        if (!LLMAState.activeThreadId && input?.value) {
            llmaShowToast(translate('Send or clear the current draft before starting another project chat.'), 'info');
            return;
        }
        // A draft saved by another Code navigation must not be silently carried into this project.
        let previousKey = `draft:code:${llmaCodeMode.pendingProject?.id || llmaCodeMode.project?.id || 'workspace'}:${llmaCodeMode.pendingWorkspace || llmaCodeMode.workspaceId || 'user:default'}`;
        let previousDraft = llmaCodeMode.drafts.get(previousKey);
        llmaCodeMode.drafts.delete(previousKey);
        let navigation = llmaThreadNavigationVersion;
        try {
            if (LLMAState.activeAssistantId && LLMAState.assistants.some(assistant => assistant.id == LLMAState.activeAssistantId)) {
                llmaStartChatWithAssistant(LLMAState.activeAssistantId, { persist: false, restoreInterrupted: false });
            }
            else {
                llmaShowWelcome();
                if (llmaThreadNavigationVersion != navigation && !LLMAState.activeThreadId) llmaCodeMode.onNewChat();
            }
        }
        finally {
            if (previousDraft !== undefined) llmaCodeMode.drafts.set(previousKey, previousDraft);
        }
        if (llmaThreadNavigationVersion == navigation || LLMAState.activeThreadId) return;
        let draftNavigation = llmaThreadNavigationVersion;
        if (!await llmaCodeMode.setWorkspace(workspaceId, { restoreDraft: false })) return;
        if (llmaThreadNavigationVersion != draftNavigation || LLMAState.activeThreadId || !llmaCodeMode.isCode
            || (llmaCodeMode.pendingWorkspace || 'user:default') != workspaceId) return;
        llmaCodeMode.pendingProject = project ? { id: project.id, revision: project.revision } : null;
        llmaCodeMode.fillPicker();
        llmaCodeMode.restoreDraft();
        this.collapsed.delete(project ? `project:${project.id}` : `workspace:${workspaceId}`);
        llmaRenderThreadList(LLMAState.threads);
    }

    /** Edit only references to workspaces the user can already access. */
    async edit(project = null) {
        let dialog = document.createElement('dialog');
        dialog.className = 'llma-folder-dialog';
        let members = project?.members || [];
        let available = llmaCodeMode.workspaces.map(workspace => ({ ...workspace, member: members.find(member => member.workspaceId == workspace.id) }));
        for (let member of members) {
            if (!available.some(workspace => workspace.id == member.workspaceId)) available.push({ id: member.workspaceId, label: `${translate('Unavailable workspace')}: ${member.workspaceId}`, member });
        }
        dialog.innerHTML = `<form class="d-flex flex-column gap-3"><h5>${translate(project ? 'Edit project' : 'New project')}</h5>
            <label>${translate('Project name')}<input class="form-control" name="name" maxlength="80" required autocomplete="off" value="${llmaEscapeHtml(project?.name || '')}"></label>
            <p>${translate('Choose existing workspaces or local Git checkouts. Shared folders are accessible to other users with Code permission.')}</p>
            ${llmaCodeMode.sharedOutputWorkspaces ? `<p class="llma-shared-output-warning" role="note">${translate('User workspace folders are shared between Code users on this server. Do not treat their files as private.')}</p>` : ''}
            <p class="text-muted">${translate('Folder aliases give the assistant a short name for each folder. Use letters, numbers, dashes or underscores.')}</p>
            <div class="llma-project-members">${available.map((workspace, index) => `<div class="d-flex gap-2 align-items-center">
                <label><input type="checkbox" data-index="${index}" ${workspace.member ? 'checked' : ''}> ${llmaEscapeHtml(workspace.label)}${workspace.userOwned === false ? ` (${translate('shared folder')})` : ''}</label>
                <input class="form-control" data-alias="${index}" aria-label="${llmaEscapeHtml(translate('Workspace alias') + ' ' + workspace.label)}" maxlength="40" pattern="[A-Za-z0-9][A-Za-z0-9_-]{0,39}" value="${llmaEscapeHtml(workspace.member?.alias || `folder${index + 1}`)}"></div>`).join('')}</div>
            <p class="text-muted">${translate('Removing a folder from a project does not delete its files. Existing chats must be explicitly refreshed after membership changes.')}</p>
            <div class="d-flex justify-content-end gap-2">${project ? `<button class="basic-button llma-project-delete" type="button">${translate('Remove project')}</button>` : ''}<button class="basic-button llma-project-cancel" type="button">${translate('Cancel')}</button><button class="basic-button btn-primary" type="submit">${translate('Save project')}</button></div></form>`;
        document.body.appendChild(dialog);
        let form = dialog.querySelector('form');
        form.querySelector('.llma-project-cancel').onclick = () => dialog.close();
        form.querySelector('.llma-project-delete')?.addEventListener('click', async () => {
            if (!confirm(translate('Remove this project? Its folders and files will not be deleted. Chats linked to it will need attention.'))) return;
            let reply = await llmaUserAction(() => llmaRequest('LLMAssistantChangeProject', { command: { action: 'delete', projectId: project.id, expectedRevision: project.revision } }), translate('Could not remove project'));
            if (reply?.success) { dialog.close(); await this.load(); llmaRenderThreadList(LLMAState.threads); }
        });
        form.onsubmit = async event => {
            event.preventDefault();
            let selected = [];
            for (let checkbox of form.querySelectorAll('[data-index]:checked')) {
                let index = Number(checkbox.dataset.index);
                selected.push({ workspaceId: available[index].id, alias: form.querySelector(`[data-alias="${index}"]`).value.trim() });
            }
            let command = { action: project ? 'update' : 'create', name: form.elements.namedItem('name').value.trim(), members: selected };
            if (project) Object.assign(command, { projectId: project.id, expectedRevision: project.revision });
            let reply = await llmaUserAction(() => llmaRequest('LLMAssistantChangeProject', { command }), translate('Could not save project'));
            if (reply?.success) { dialog.close(); await this.load(); llmaRenderThreadList(LLMAState.threads); }
        };
        dialog.onclose = () => dialog.remove();
        dialog.showModal();
    }

    /** Manage isolated worktrees for the selected project repository. */
    worktreeDialog() {
        let threadId = LLMAState.activeThreadId;
        let project = this.projects.find(item => item.id == llmaCodeMode.project?.id);
        if (!threadId || !project || document.querySelector('.llma-worktree-dialog')) return;
        let dialog = document.createElement('dialog');
        dialog.className = 'llma-folder-dialog llma-worktree-dialog';
        let options = project.members.map(member => {
            let workspace = llmaCodeMode.workspaces.find(item => item.id == member.workspaceId);
            return `<option value="${llmaEscapeHtml(member.workspaceId)}">${llmaEscapeHtml(workspace?.label || member.alias)}</option>`;
        }).join('');
        dialog.innerHTML = `<form class="llma-worktree-manager"><header class="llma-worktree-header">
                <div><h5>${translate('Worktrees')}</h5><p>${translate('Separate folders for parallel work in this project.')}</p></div>
                <button class="llma-worktree-close" type="button" aria-label="${translate('Close worktrees')}">×</button></header>
            ${options ? `<div class="llma-worktree-toolbar"><label>${translate('Repository')}<select class="form-select" name="workspace">${options}</select></label>
                <button class="basic-button llma-worktree-list" type="button">${translate('Refresh')}</button></div>
                <div class="llma-worktree-results" aria-live="polite"></div>` : `<div class="llma-worktree-empty">${translate('Add a repository to this project to use worktrees.')}</div>`}
            <details class="llma-worktree-help"><summary>${translate('How worktrees work')}</summary>
                <p>${translate('A new worktree starts from committed HEAD; uncommitted and untracked files are not copied. Other project folders stay shared.')}</p>
                <p>${translate('Creating a worktree requires shell execution permission because Git may run repository hooks or filters. Shell commands are not sandboxed.')}</p>
                <p>${translate('Child agents share this chat’s worktrees unless started with their own isolated worktree.')}</p></details>
            <div role="alert" class="llma-worktree-error"></div>
            <footer class="llma-worktree-footer"><button class="basic-button llma-worktree-cancel" type="button">${translate('Close')}</button>${options ? `<button class="basic-button btn-primary llma-worktree-create" type="submit">${translate('Create worktree')}</button>` : ''}</footer></form>`;
        document.body.appendChild(dialog);
        let form = dialog.querySelector('form');
        let submit = form.querySelector('[type=submit]');
        let error = form.querySelector('[role=alert]');
        let close = form.querySelector('.llma-worktree-close');
        let cancel = form.querySelector('.llma-worktree-cancel');
        let select = form.elements.namedItem('workspace');
        let inspect = form.querySelector('.llma-worktree-list');
        let results = form.querySelector('.llma-worktree-results');
        let busy = false;
        let loading = false;
        let sequence = 0;
        let disableControls = () => {
            if (submit) submit.disabled = busy || loading || !!llmaCodeMode.worktrees?.[select.value];
            if (inspect) inspect.disabled = busy || loading;
            if (select) select.disabled = busy;
            close.disabled = busy;
            cancel.disabled = busy;
        };
        let current = () => threadId == LLMAState.activeThreadId && llmaCodeMode.project?.id == project.id;
        let checkReady = (allowUnconfirmed = false) => {
            if (!current()) { dialog.close(); return false; }
            if (busy || LLMAState.isGenerating || llmaCodeMode.workspaceChange || llmaCodeMode.creatingThread
                || (allowUnconfirmed ? llmaCodeMode.workspaceChanging : llmaCodeMode.workspaceBlocked)) {
                error.textContent = translate('Wait for the current operation to finish.');
                return false;
            }
            if (document.getElementById('llma-input')?.value || llmaAttachmentReading() || LLMAState.attachedImage || llmaChatDocuments.hasPending()) {
                error.textContent = translate('Send or clear the draft and attachments before changing workspaces.');
                return false;
            }
            return true;
        };
        /** Change one binding or remove one server-verified unused worktree. */
        let mutate = async (action, tree) => {
            let allowUnconfirmed = action == 'detach';
            if (!checkReady(allowUnconfirmed)) return;
            let workspaceId = select.value;
            let branch = tree.branch || '';
            let head = tree.head || '';
            let name = branch || translate('Detached HEAD');
            let expectedWorkspace = llmaCodeMode.workspaceId || 'user:default';
            let expectedScope = llmaCodeMode.scopeToken;
            let targetScope = null;
            let detachAll = false;
            let warning = action == 'remove'
                ? `${translate('Remove the worktree folder')} “${name}”? ${translate('Its files will be deleted. The Git branch will be kept. Worktrees with changes or references cannot be removed. Stop other programs using this folder; they may change files during removal.')}`
                : `${translate('Use this worktree in this chat')}? ${translate('The chat will use its existing files and branch.')}`;
            if (action == 'detach') {
                if (!expectedScope) {
                    error.textContent = translate('This chat has no saved workspace confirmation. Its worktree cannot be released automatically; review the project or start a new chat.');
                    return;
                }
                busy = true;
                disableControls();
                try {
                    let preview = await llmaRequest('LLMAssistantPreviewWorktreeDetach', { threadId, workspaceId, expectedWorkspace, expectedScope });
                    if (!preview?.success || !preview.scopeCandidate || !Array.isArray(preview.folders) || !preview.folders.length || preview.folders.some(folder => !folder.path)) {
                        throw new Error(preview?.error || translate('Could not review the target folders'));
                    }
                    targetScope = preview.scopeCandidate;
                    detachAll = preview.releaseAllRequired === true;
                    let folders = preview.folders.map(folder => `${folder.workspaceId}: ${folder.path}`).join('\n');
                    warning = detachAll
                        ? translate('The other worktrees are unavailable too. Release all worktrees from this chat? Their files stay in place.')
                        : translate('Release this worktree from the chat? Its files stay in place.');
                    warning += '\n\n' + translate('The chat will use these folders. Original folders may contain unrelated uncommitted changes:') + '\n' + folders;
                }
                catch (ex) {
                    if (dialog.isConnected) error.textContent = llmaShortError(ex) || translate('Could not review the target folders');
                    return;
                }
                finally { busy = false; disableControls(); }
                if (!current() || select.value != workspaceId || (llmaCodeMode.workspaceId || 'user:default') != expectedWorkspace || llmaCodeMode.scopeToken != expectedScope || !checkReady(true)) return;
            }
            if (action == 'attach' && !branch) warning += '\n\n' + translate('This worktree has a detached HEAD. Create a branch before committing if you want to retain new commits.');
            if (!confirm(warning)) return;
            let heldUnconfirmed = allowUnconfirmed && llmaLeafCoordinator.unconfirmed.has(threadId);
            if (heldUnconfirmed) llmaLeafCoordinator.unconfirmed.delete(threadId);
            let release = llmaLeafCoordinator.acquire(threadId);
            if (heldUnconfirmed) llmaLeafCoordinator.unconfirmed.add(threadId);
            if (!release) return;
            let uncertain = false;
            busy = true;
            disableControls();
            error.textContent = '';
            llmaCodeMode.workspaceRevisions.set(threadId, llmaCodeMode.workspaceRevision(threadId) + 1);
            llmaCodeMode.workspaceChangeThread = threadId;
            let operation = (async () => {
                uncertain = true;
                let route = action == 'remove' ? 'LLMAssistantRemoveProjectWorktree' : action == 'detach' ? 'LLMAssistantDetachProjectWorktree' : 'LLMAssistantAttachProjectWorktree';
                let payload = { threadId, workspaceId, expectedWorkspace, expectedScope };
                if (action != 'detach') Object.assign(payload, { worktreeId: tree.id, expectedHead: head, expectedBranch: branch });
                else Object.assign(payload, { expectedTargetScope: targetScope, detachAll });
                let reply = await llmaRequest(route, payload);
                if (!reply?.success) { uncertain = false; throw new Error(reply?.error || translate('Could not update worktree')); }
                if (action != 'remove') {
                    let thread = typeof reply.thread == 'string' ? JSON.parse(reply.thread) : reply.thread;
                    if (!thread || thread.id != threadId || thread.projectId != project.id || !thread.scopeToken
                        || (action == 'attach' && thread.worktrees?.[workspaceId]?.id != tree.id)
                        || (action == 'detach' && (thread.worktrees?.[workspaceId] || (detachAll && Object.keys(thread.worktrees || {}).length)))) throw new Error(translate('Could not confirm the workspace change.'));
                    if (action == 'detach') {
                        llmaCodeMode.workspaceUnconfirmed.delete(threadId);
                        llmaLeafCoordinator.unconfirmed.delete(threadId);
                    }
                    if (LLMAState.activeThreadId == threadId) llmaCodeMode.onThreadLoaded(thread);
                }
                uncertain = false;
            })();
            llmaCodeMode.workspaceChange = operation;
            llmaCodeMode.fillPicker();
            llmaCodeMode.syncWorkspaceControls();
            try {
                await operation;
                llmaShowToast(action == 'remove' ? translate('Worktree removed.') : action == 'detach' ? translate('Worktree released from this chat.') : translate('Worktree attached to this chat.'), 'success');
            }
            catch (ex) {
                if (uncertain) {
                    llmaCodeMode.workspaceUnconfirmed.add(threadId);
                    llmaLeafCoordinator.unconfirmed.add(threadId);
                }
                error.textContent = (llmaShortError(ex) || translate('Could not update worktree')) + (uncertain ? ' ' + translate('Reopen this chat before continuing.') : '');
            }
            finally {
                llmaCodeMode.workspaceChange = null;
                llmaCodeMode.workspaceChangeThread = null;
                llmaCodeMode.fillPicker();
                llmaCodeMode.syncWorkspaceControls();
                busy = false;
                disableControls();
                release();
            }
            if (!uncertain && dialog.isConnected) await load();
        };
        /** Render text supplied by the server without treating paths or branch names as HTML. */
        let render = (trees, workspaceId, warning = '') => {
            results.replaceChildren();
            if (warning) {
                let note = document.createElement('div');
                note.className = 'llma-worktree-notice';
                note.textContent = warning;
                results.appendChild(note);
            }
            if (!trees.length) {
                let empty = document.createElement('div');
                empty.className = 'llma-worktree-empty';
                empty.textContent = translate('No worktrees yet. Create one to give this chat its own folder.');
                results.appendChild(empty);
                return;
            }
            for (let [index, tree] of trees.entries()) {
                let card = document.createElement('article');
                card.className = 'llma-worktree-card';
                let top = document.createElement('div');
                top.className = 'llma-worktree-card-top';
                let label = document.createElement('div');
                label.className = 'llma-worktree-card-label';
                let branch = document.createElement('strong');
                branch.className = 'llma-worktree-branch';
                let branchName = tree.branch || translate('Detached HEAD');
                let generated = /^llm\/[0-9a-f]{32}$/i.test(branchName);
                branch.title = branchName;
                branch.textContent = generated ? `${translate('Worktree')} ${index + 1}` : branchName;
                let subtitle = document.createElement('span');
                subtitle.className = 'llma-worktree-subtitle';
                let parts = [generated ? `${translate('Branch')} ${branchName.slice(0, 12)}…` : (tree.head ? `${translate('Commit')} ${String(tree.head).slice(0, 12)}` : translate('Commit unavailable'))];
                if (tree.dirty === true) parts.push(translate('Uncommitted changes'));
                if (tree.locked) parts.push(translate('Locked'));
                if (tree.submodules) parts.push(translate('Contains submodules'));
                if (tree.sharedRoot) parts.push(translate('Overlaps a shared folder'));
                if (tree.dirty === null && !tree.unavailable) parts.push(translate('Changes could not be checked'));
                subtitle.textContent = parts.join(' · ');
                label.append(branch, subtitle);
                let state = document.createElement('span');
                let isCurrent = tree.currentChat === true || llmaCodeMode.worktrees?.[workspaceId]?.id == tree.id;
                state.className = `llma-worktree-badge${isCurrent ? ' llma-worktree-badge-current' : ''}`;
                state.textContent = tree.unavailable ? translate('Unavailable') : isCurrent ? translate('This chat') : tree.locked ? translate('Locked') : tree.state == 'available' ? translate('Available') : tree.state == 'in_use' ? translate('In use') : tree.state == 'unknown' ? translate('Status unknown') : translate('Managed');
                top.append(label, state);
                let choices = [];
                if (isCurrent) choices.push(['detach', translate('Release from chat')]);
                if (tree.attachable && !llmaCodeMode.worktrees?.[workspaceId]) choices.push(['attach', translate('Use in this chat')]);
                if (tree.removable) choices.push(['remove', translate('Remove worktree')]);
                if (choices.length) {
                    let menu = document.createElement('details');
                    menu.className = 'llma-worktree-actions';
                    let toggle = document.createElement('summary');
                    toggle.textContent = translate('Actions');
                    let buttons = document.createElement('div');
                    buttons.className = 'llma-worktree-actions-menu';
                    for (let [action, title] of choices) {
                        let button = document.createElement('button');
                        button.type = 'button';
                        button.className = `llma-worktree-action llma-worktree-action-${action}`;
                        button.textContent = title;
                        button.addEventListener('click', () => { menu.open = false; mutate(action, tree); });
                        buttons.appendChild(button);
                    }
                    menu.append(toggle, buttons);
                    top.appendChild(menu);
                }
                card.appendChild(top);
                let detail = document.createElement('details');
                detail.className = 'llma-worktree-details';
                let summary = document.createElement('summary');
                summary.textContent = translate('Details');
                let pathRow = document.createElement('div');
                pathRow.className = 'llma-worktree-path-row';
                let path = document.createElement('code');
                path.className = 'llma-worktree-path';
                path.textContent = tree.path || '';
                pathRow.appendChild(path);
                if (navigator.clipboard?.writeText && tree.path) {
                    let copy = document.createElement('button');
                    copy.type = 'button';
                    copy.className = 'basic-button llma-worktree-copy';
                    copy.textContent = translate('Copy path');
                    copy.addEventListener('click', async () => {
                        try { await navigator.clipboard.writeText(tree.path); llmaShowToast(translate('Path copied.'), 'success'); }
                        catch { llmaShowToast(translate('Could not copy the path. Select it to copy manually.'), 'error'); }
                    });
                    pathRow.appendChild(copy);
                }
                detail.append(summary, pathRow);
                if (tree.path) card.appendChild(detail);
                results.appendChild(card);
            }
        };
        let load = async () => {
            if (!current()) { dialog.close(); return; }
            let workspaceId = select.value;
            let expectedWorkspace = llmaCodeMode.workspaceId || 'user:default';
            let expectedScope = llmaCodeMode.scopeToken;
            let run = ++sequence;
            loading = true;
            disableControls();
            results.textContent = translate('Loading worktrees…');
            try {
                let reply = await llmaRequest('LLMAssistantListProjectWorktrees', { threadId, workspaceId, expectedWorkspace, expectedScope });
                if (!reply?.success || !Array.isArray(reply.worktrees)) throw new Error(reply?.error || translate('Could not list worktrees'));
                if (!dialog.isConnected || run != sequence || select.value != workspaceId || !current() || llmaCodeMode.scopeToken != expectedScope) return;
                render(reply.worktrees, workspaceId, reply.warning || '');
            }
            catch (ex) {
                if (dialog.isConnected && run == sequence) {
                    let existing = llmaCodeMode.worktrees?.[workspaceId];
                    if (existing) {
                        render([{ id: existing.id, branch: existing.branch, currentChat: true, unavailable: true }], workspaceId,
                            translate('This chat’s worktree is unavailable. Release it to review the original project folders.'));
                    }
                    else results.textContent = llmaShortError(ex) || translate('Could not list worktrees');
                }
            }
            finally {
                if (run == sequence) { loading = false; disableControls(); }
            }
        };
        select?.addEventListener('change', () => { disableControls(); load(); });
        inspect?.addEventListener('click', load);
        close.onclick = () => dialog.close();
        cancel.onclick = () => dialog.close();
        dialog.onclose = () => dialog.remove();
        dialog.oncancel = event => { if (busy) event.preventDefault(); };
        form.onsubmit = async event => {
            event.preventDefault();
            if (!checkReady()) return;
            let release = llmaLeafCoordinator.acquire(threadId);
            if (!release) return;
            let workspaceId = select.value;
            let expectedWorkspace = llmaCodeMode.workspaceId || 'user:default';
            let expectedScope = llmaCodeMode.scopeToken;
            let uncertain = false;
            busy = true;
            disableControls();
            error.textContent = '';
            llmaCodeMode.workspaceRevisions.set(threadId, llmaCodeMode.workspaceRevision(threadId) + 1);
            llmaCodeMode.workspaceChangeThread = threadId;
            let operation = (async () => {
                uncertain = true;
                let reply = await llmaRequest('LLMAssistantCreateProjectWorktree', { threadId, workspaceId, expectedWorkspace, expectedScope });
                if (!reply?.success) { uncertain = false; throw new Error(reply?.error || translate('Could not create worktree')); }
                let thread = typeof reply.thread == 'string' ? JSON.parse(reply.thread) : reply.thread;
                if (!thread || thread.id != threadId || thread.projectId != project.id || !thread.scopeToken || !thread.worktrees?.[workspaceId]) throw new Error(translate('Could not confirm the new workspace.'));
                uncertain = false;
                if (LLMAState.activeThreadId == threadId) llmaCodeMode.onThreadLoaded(thread);
            })();
            llmaCodeMode.workspaceChange = operation;
            llmaCodeMode.fillPicker();
            llmaCodeMode.syncWorkspaceControls();
            try {
                await operation;
                llmaShowToast(translate('Worktree created for this chat.'), 'success');
            }
            catch (ex) {
                if (uncertain) {
                    llmaCodeMode.workspaceUnconfirmed.add(threadId);
                    llmaLeafCoordinator.unconfirmed.add(threadId);
                }
                error.textContent = (llmaShortError(ex) || translate('Could not create worktree')) + (uncertain ? ' ' + translate('Reopen this chat before continuing.') : '');
            }
            finally {
                llmaCodeMode.workspaceChange = null;
                llmaCodeMode.workspaceChangeThread = null;
                llmaCodeMode.fillPicker();
                llmaCodeMode.syncWorkspaceControls();
                busy = false;
                disableControls();
                release();
            }
            if (!uncertain && dialog.isConnected) await load();
        };
        dialog.showModal();
        disableControls();
        if (select) load();
    }

    /** Preview dependent local branches before opening their GitHub compare pages. */
    previewStack() {
        let threadId = LLMAState.activeThreadId;
        let expectedWorkspace = llmaCodeMode.workspaceId || 'user:default';
        let expectedScope = llmaCodeMode.scopeToken;
        let dialog = document.createElement('dialog');
        dialog.className = 'llma-folder-dialog';
        dialog.innerHTML = `<form class="d-flex flex-column gap-3"><h5>${translate('Preview PR stack')}</h5>
            <p>${translate('Enter local branches in dependency order, starting with the branch closest to the base. Each branch must include the previous branch’s commits.')}</p>
            <label>${translate('Base branch')}<input class="form-control" name="base" required autocomplete="off" placeholder="main"></label>
            <label>${translate('Branches, one per line')}<textarea class="form-control" name="branches" required rows="4" spellcheck="false"></textarea></label>
            <p class="text-muted">${translate('Preview is local and read-only. Push all branches first, then create pull requests on GitHub from the bottom up. GitHub may offer to link them as a stack. Opening a link does not create a pull request.')}</p>
            <div class="llma-stack-results" aria-live="polite"></div>
            <div class="d-flex justify-content-end gap-2"><button class="basic-button" type="button">${translate('Close')}</button><button class="basic-button btn-primary" type="submit">${translate('Preview')}</button></div></form>`;
        document.body.appendChild(dialog);
        let form = dialog.querySelector('form');
        let results = form.querySelector('.llma-stack-results');
        let submit = form.querySelector('[type=submit]');
        let close = form.querySelector('[type=button]');
        let linking = false;
        form.addEventListener('input', () => results.replaceChildren());
        close.onclick = () => dialog.close();
        dialog.onclose = () => dialog.remove();
        dialog.oncancel = event => { if (linking) event.preventDefault(); };
        form.onsubmit = async event => {
            event.preventDefault();
            results.replaceChildren();
            if (LLMAState.activeThreadId != threadId || (llmaCodeMode.workspaceId || 'user:default') != expectedWorkspace || llmaCodeMode.scopeToken != expectedScope) {
                results.textContent = translate('The chat workspace changed. Close this dialog and open it again.');
                return;
            }
            let branches = form.elements.namedItem('branches').value.split(/\r?\n/).map(branch => branch.trim()).filter(Boolean);
            let baseBranch = form.elements.namedItem('base').value.trim();
            if (!branches.length) {
                results.textContent = translate('Enter at least one branch.');
                return;
            }
            submit.disabled = true;
            try {
                let reply = await llmaRequest('LLMAssistantPreviewPullRequestStack', { threadId, expectedWorkspace, expectedScope, baseBranch, branches });
                if (!reply?.success || !Array.isArray(reply.layers)) throw new Error(reply?.error || translate('Could not preview the stack'));
                if (!dialog.isConnected) return;
                if (form.elements.namedItem('base').value.trim() != baseBranch || form.elements.namedItem('branches').value.split(/\r?\n/).map(branch => branch.trim()).filter(Boolean).join('\n') != branches.join('\n')) return;
                if (LLMAState.activeThreadId != threadId || (llmaCodeMode.workspaceId || 'user:default') != expectedWorkspace || llmaCodeMode.scopeToken != expectedScope) {
                    results.textContent = translate('The chat workspace changed. Close this dialog and open it again.');
                    return;
                }
                let list = document.createElement('ol');
                for (let layer of reply.layers) {
                    let item = document.createElement('li');
                    let label = document.createElement('span');
                    label.textContent = `${layer.base} ← ${layer.head} (${String(layer.headCommit || '').slice(0, 12)}) `;
                    item.appendChild(label);
                    if (layer.compareUrl) {
                        try {
                            let url = new URL(layer.compareUrl);
                            if (url.protocol == 'https:' && url.hostname == 'github.com') {
                                let link = document.createElement('a');
                                link.href = url.href;
                                link.target = '_blank';
                                link.rel = 'noopener noreferrer';
                                link.textContent = translate('Open comparison on GitHub');
                                item.appendChild(link);
                            }
                        }
                        catch { /* Ignore invalid remote URLs. */ }
                    }
                    else {
                        let hint = document.createElement('span');
                        hint.textContent = translate('No GitHub comparison link is available for this repository.');
                        item.appendChild(hint);
                    }
                    list.appendChild(item);
                }
                results.appendChild(list);
                let repo;
                try { repo = new URL(reply.repositoryUrl); } catch { repo = null; }
                if (repo?.protocol == 'https:' && repo.hostname == 'github.com' && /^\/[A-Za-z0-9_.-]+\/[A-Za-z0-9_.-]+$/.test(repo.pathname) && !repo.search && !repo.hash && reply.layers.length > 1) {
                    let section = document.createElement('section');
                    section.className = 'd-flex flex-column gap-2';
                    let heading = document.createElement('strong');
                    heading.textContent = translate('Link existing pull requests on GitHub');
                    let info = document.createElement('p');
                    info.textContent = translate('Enter existing PR numbers in the same order and a GitHub token with Pull requests: write permission for this repository. The token is sent to Swarm for this request and is not saved by LLMAssistant.');
                    let race = document.createElement('p');
                    race.textContent = translate('PR branches can change while GitHub links the stack; verify the final stack on GitHub.');
                    section.append(heading, info, race);
                    let numberFields = [];
                    for (let layer of reply.layers) {
                        let label = document.createElement('label');
                        label.textContent = `${layer.base} ← ${layer.head} ${translate('PR number')}`;
                        let input = document.createElement('input');
                        input.className = 'form-control';
                        input.type = 'text';
                        input.inputMode = 'numeric';
                        input.autocomplete = 'off';
                        label.appendChild(input);
                        section.appendChild(label);
                        numberFields.push(input);
                    }
                    let tokenLabel = document.createElement('label');
                    tokenLabel.textContent = translate('GitHub token (used once)');
                    let tokenInput = document.createElement('input');
                    tokenInput.type = 'password';
                    tokenInput.autocomplete = 'off';
                    tokenInput.className = 'form-control';
                    tokenLabel.appendChild(tokenInput);
                    let feedback = document.createElement('div');
                    feedback.setAttribute('role', 'status');
                    let link = document.createElement('button');
                    link.type = 'button';
                    link.className = 'basic-button';
                    link.textContent = translate('Review and link PRs');
                    section.append(tokenLabel, feedback, link);
                    // Editing link inputs must not erase the preview itself.
                    section.addEventListener('input', event => event.stopPropagation());
                    section.addEventListener('keydown', event => { if (event.key == 'Enter') event.preventDefault(); });
                    link.addEventListener('click', async () => {
                        let numbers = numberFields.map(input => input.value.trim());
                        let token = tokenInput.value.trim();
                        tokenInput.value = '';
                        if (!window.isSecureContext) {
                            feedback.textContent = translate('Use HTTPS or a local connection before sending a GitHub token.');
                            return;
                        }
                        if (!token || numbers.some(number => !/^[1-9][0-9]*$/.test(number)) || new Set(numbers).size != numbers.length) {
                            feedback.textContent = translate('Enter a token and a different valid PR number for each layer.');
                            return;
                        }
                        if (LLMAState.activeThreadId != threadId || (llmaCodeMode.workspaceId || 'user:default') != expectedWorkspace || llmaCodeMode.scopeToken != expectedScope) {
                            feedback.textContent = translate('The chat workspace changed. Close this dialog and open it again.');
                            return;
                        }
                        let review = reply.layers.map((layer, index) => `#${numbers[index]}: ${layer.base} (${layer.baseCommit}) ← ${layer.head} (${layer.headCommit})`).join('\n');
                        if (!confirm(`${translate('Link these existing pull requests on GitHub?')}\n\n${repo.href}\n${review}`)) return;
                        linking = true;
                        let completed = false;
                        let fields = [submit, close, link, form.elements.namedItem('base'), form.elements.namedItem('branches'), tokenInput, ...numberFields];
                        for (let field of fields) field.disabled = true;
                        feedback.textContent = translate('Linking pull requests…');
                        try {
                            // This request intentionally bypasses genericRequest: it may log input on errors.
                            let body = JSON.stringify({ session_id, threadId, expectedWorkspace, expectedScope, baseBranch, branches,
                                pullRequests: numbers, expectedRepositoryUrl: reply.repositoryUrl,
                                expectedCommits: reply.layers.map(layer => ({ baseCommit: layer.baseCommit, headCommit: layer.headCommit })), token });
                            token = '';
                            let response = await fetch('API/LLMAssistantLinkPullRequestStack', { method: 'POST', credentials: 'same-origin', redirect: 'error',
                                cache: 'no-store', headers: { 'Content-Type': 'application/json' }, body });
                            body = '';
                            let linked = await response.json();
                            if (!response.ok || !linked?.success || !Number.isInteger(linked.stackNumber)) throw new Error();
                            feedback.textContent = translate('Pull requests linked on GitHub.');
                            completed = true;
                        }
                        catch {
                            feedback.textContent = translate('Could not confirm the result. Check GitHub for an existing stack before retrying.');
                        }
                        finally {
                            token = '';
                            linking = false;
                            for (let field of fields) field.disabled = false;
                            link.disabled = completed;
                            tokenInput.value = '';
                        }
                    });
                    results.appendChild(section);
                }
            }
            catch (error) {
                if (dialog.isConnected) results.textContent = llmaShortError(error) || translate('Could not preview the stack');
            }
            finally {
                submit.disabled = false;
            }
        };
        dialog.showModal();
    }

    /** Bind the short-lived sidebar controls after each list render. */
    bind(list) {
        list.querySelector('.llma-project-create')?.addEventListener('click', () => this.edit());
        list.querySelector('.llma-project-retry')?.addEventListener('click', async () => { await this.load(); llmaRenderThreadList(LLMAState.threads); });
        list.querySelector('.llma-project-open')?.addEventListener('click', () => llmaCodeMode.openExistingFolder({ assign: false }));
        for (let section of list.querySelectorAll('.llma-project-section')) {
            let id = section.dataset.projectKey;
            section.querySelector('.llma-project-toggle')?.addEventListener('click', () => {
                if (this.collapsed.has(id)) this.collapsed.delete(id); else this.collapsed.add(id);
                llmaRenderThreadList(LLMAState.threads);
                Array.from(list.querySelectorAll('.llma-project-section')).find(item => item.dataset.projectKey == id)?.querySelector('.llma-project-toggle')?.focus({ preventScroll: true });
            });
            let project = this.projects.find(project => `project:${project.id}` == id);
            section.querySelector('.llma-project-edit')?.addEventListener('click', () => this.edit(project));
            section.querySelector('.llma-project-refresh')?.addEventListener('click', async () => {
                await this.load();
                let currentProject = this.projects.find(item => item.id == project.id);
                llmaRenderThreadList(LLMAState.threads);
                if (!this.loaded || !currentProject || llmaCodeMode.project?.id != project.id) return;
                let current = llmaCodeMode.workspaceId || 'user:default';
                if (!currentProject.members.some(member => member.workspaceId == current)) {
                    llmaShowToast(translate('Select an available project folder to refresh this chat.'), 'info');
                    return;
                }
                llmaCodeMode.setWorkspace(current, { confirmProject: true });
            });
            section.querySelector('.llma-project-new')?.addEventListener('click', () => {
                let workspace = project ? project.members.find(member => llmaCodeMode.workspaces.some(item => item.id == member.workspaceId))?.workspaceId : id.slice('workspace:'.length);
                this.start(workspace, project);
            });
        }
    }
}

const llmaProjects = new LLMACodeProjects();
