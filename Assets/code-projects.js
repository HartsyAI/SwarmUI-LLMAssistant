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
            + `<button type="button" class="llma-project-toggle" aria-expanded="${expanded}" aria-label="${llmaEscapeHtml(translate(expanded ? 'Collapse project' : 'Expand project') + ' ' + project.label)}">`
            + `${expanded ? '▾' : '▸'} <svg class="llma-folder-icon" aria-hidden="true" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.5"><path d="M3 6a2 2 0 0 1 2-2h5l2 2h7a2 2 0 0 1 2 2v10a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2z"/></svg><span class="llma-project-name">${label}</span> <small>${project.threads.length}</small></button>${refresh}${edit}${newChat}</div>`;
    }

    /** Start a project draft only after the existing navigation safeguards succeed. */
    async start(workspaceId, project = null) {
        if (!llmaCodeMode.isCode || !llmaCodeMode.canUse || !llmaCodeMode.workspaces.some(workspace => workspace.id == workspaceId)) {
            llmaShowToast(translate('This project workspace is no longer available.'), 'error');
            return;
        }
        if (LLMAState.isGenerating || llmaCodeMode.workspaceChanging || llmaCodeMode.creatingThread) {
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

    /** Choose a project repository to isolate in a worktree for this chat. */
    worktreeDialog() {
        let threadId = LLMAState.activeThreadId;
        let project = this.projects.find(item => item.id == llmaCodeMode.project?.id);
        if (!threadId || !project || document.querySelector('.llma-worktree-dialog')) return;
        let dialog = document.createElement('dialog');
        dialog.className = 'llma-folder-dialog llma-worktree-dialog';
        let options = project.members.map(member => {
            let workspace = llmaCodeMode.workspaces.find(item => item.id == member.workspaceId);
            return `<option value="${llmaEscapeHtml(member.workspaceId)}">${llmaEscapeHtml(workspace?.label || member.workspaceId)} (${llmaEscapeHtml(member.alias)})</option>`;
        }).join('');
        let existing = Object.entries(llmaCodeMode.worktrees || {}).map(([id, tree]) => `<li>${llmaEscapeHtml(id)}: ${llmaEscapeHtml(tree.branch)} (${llmaEscapeHtml(String(tree.baseCommit || '').slice(0, 12))})</li>`).join('');
        dialog.innerHTML = `<form class="d-flex flex-column gap-3"><h5>${translate('Chat worktrees')}</h5>
            <p>${translate('Create a separate branch and folder for one Git repository in this chat. It starts from the repository’s committed HEAD; uncommitted and untracked files are not copied.')}</p>
            <p>${translate('Creating a worktree requires shell execution permission. Git checkout may run code configured by the repository, such as hooks or filters.')}</p>
            <p>${translate('Other project folders remain shared. Child agents inherit this chat’s worktrees unless separately isolated. Shell commands can still access other locations allowed by the server.')}</p>
            ${existing ? `<p>${translate('Existing worktrees for this chat and their created branches')}:</p><ul>${existing}</ul>` : ''}
            ${options ? `<label>${translate('Project repository')}<select class="form-select" name="workspace">${options}</select></label>
                <button class="basic-button llma-worktree-list" type="button">${translate('Inspect managed worktrees')}</button>
                <div class="llma-worktree-results" aria-live="polite"></div>` : `<p>${translate('Every project folder already has a worktree.')}</p>`}
            <div role="alert" class="text-danger"></div>
            <div class="d-flex justify-content-end gap-2"><button class="basic-button llma-worktree-close" type="button">${translate('Close')}</button>${options ? `<button class="basic-button btn-primary" type="submit">${translate('Create worktree')}</button>` : ''}</div></form>`;
        document.body.appendChild(dialog);
        let form = dialog.querySelector('form');
        let submit = form.querySelector('[type=submit]');
        let error = form.querySelector('[role=alert]');
        let close = form.querySelector('.llma-worktree-close');
        let select = form.elements.namedItem('workspace');
        let inspect = form.querySelector('.llma-worktree-list');
        let results = form.querySelector('.llma-worktree-results');
        let updateChoice = () => {
            if (submit) submit.disabled = !!llmaCodeMode.worktrees?.[select.value];
            if (results) results.replaceChildren();
        };
        select?.addEventListener('change', updateChoice);
        updateChoice();
        close.onclick = () => dialog.close();
        dialog.onclose = () => dialog.remove();
        let busy = false;
        dialog.oncancel = event => { if (busy) event.preventDefault(); };
        inspect?.addEventListener('click', async () => {
            if (threadId != LLMAState.activeThreadId || llmaCodeMode.project?.id != project.id) { dialog.close(); return; }
            let workspaceId = select.value;
            let expectedWorkspace = llmaCodeMode.workspaceId || 'user:default';
            let expectedScope = llmaCodeMode.scopeToken;
            results.textContent = translate('Loading managed worktrees…');
            inspect.disabled = true;
            try {
                let reply = await llmaRequest('LLMAssistantListProjectWorktrees', { threadId, workspaceId, expectedWorkspace, expectedScope });
                if (!reply?.success || !Array.isArray(reply.worktrees)) throw new Error(reply?.error || translate('Could not list worktrees'));
                if (!dialog.isConnected || select.value != workspaceId || LLMAState.activeThreadId != threadId || llmaCodeMode.scopeToken != expectedScope) return;
                results.replaceChildren();
                let note = document.createElement('p');
                note.textContent = translate('These worktrees may be in use or unbound. Inspect their files and recover them manually if needed; this list does not change them.');
                results.appendChild(note);
                if (!reply.worktrees.length) {
                    let empty = document.createElement('p');
                    empty.textContent = translate('No managed worktrees found for this repository.');
                    results.appendChild(empty);
                }
                for (let tree of reply.worktrees) {
                    let item = document.createElement('div');
                    let branch = document.createElement('div');
                    branch.textContent = `${translate('Current branch')}: ${tree.branch || translate('(detached)')} · HEAD ${String(tree.head || '').slice(0, 12)}`;
                    let location = document.createElement('code');
                    location.className = 'text-break';
                    location.textContent = tree.path || '';
                    item.append(branch, location);
                    if (navigator.clipboard?.writeText && tree.path) {
                        let copy = document.createElement('button');
                        copy.type = 'button';
                        copy.className = 'basic-button ms-2';
                        copy.textContent = translate('Copy path');
                        copy.addEventListener('click', async () => {
                            try { await navigator.clipboard.writeText(tree.path); llmaShowToast(translate('Path copied.'), 'success'); }
                            catch { llmaShowToast(translate('Could not copy the path. Select it to copy manually.'), 'error'); }
                        });
                        item.appendChild(copy);
                    }
                    results.appendChild(item);
                }
            }
            catch (ex) {
                if (dialog.isConnected) results.textContent = llmaShortError(ex) || translate('Could not list worktrees');
            }
            finally { inspect.disabled = busy; }
        });
        form.onsubmit = async event => {
            event.preventDefault();
            if (threadId != LLMAState.activeThreadId || llmaCodeMode.project?.id != project.id) { dialog.close(); return; }
            if (LLMAState.isGenerating || llmaCodeMode.workspaceChange || llmaCodeMode.creatingThread || llmaCodeMode.workspaceBlocked) {
                error.textContent = translate('Wait for the current operation to finish before creating a worktree.');
                return;
            }
            if (document.getElementById('llma-input')?.value || llmaAttachmentReading() || LLMAState.attachedImage || llmaChatDocuments.hasPending()) {
                error.textContent = translate('Send or clear the current draft and attachments before changing projects.');
                return;
            }
            let release = llmaLeafCoordinator.acquire(threadId);
            if (!release) return;
            let workspaceId = form.elements.namedItem('workspace').value;
            let expectedWorkspace = llmaCodeMode.workspaceId || 'user:default';
            let expectedScope = llmaCodeMode.scopeToken;
            let uncertain = false;
            busy = true;
            submit.disabled = true;
            close.disabled = true;
            inspect.disabled = true;
            select.disabled = true;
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
                return true;
            })();
            llmaCodeMode.workspaceChange = operation;
            llmaCodeMode.fillPicker();
            llmaCodeMode.syncWorkspaceControls();
            try {
                await operation;
                dialog.close();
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
                submit.disabled = false;
                close.disabled = false;
                inspect.disabled = false;
                select.disabled = false;
                busy = false;
                updateChoice();
                release();
            }
        };
        dialog.showModal();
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
