/** Code projects are the workspaces already authorized for this user. */
class LLMACodeProjects {
    constructor() {
        this.collapsed = new Set();
    }

    /** Include empty authorized workspaces and keep chats with unavailable roots visible. */
    entries(roots) {
        let projects = llmaCodeMode.workspaces.map(workspace => ({ id: workspace.id, label: workspace.label, available: true, threads: [] }));
        let byId = new Map(projects.map(project => [project.id, project]));
        for (let thread of roots) {
            let id = thread.workspace || 'user:default';
            let project = byId.get(id);
            if (!project) {
                project = { id, label: `${translate('Unavailable workspace')}: ${id}`, available: false, threads: [] };
                projects.push(project);
                byId.set(id, project);
            }
            project.threads.push(thread);
        }
        return projects;
    }

    /** Show creation actions only where Code mode has been granted. */
    actionsHtml() {
        if (!llmaCodeMode.canUse) return '';
        return `<div class="llma-project-actions"><button type="button" class="llma-project-create">+ ${translate('New project')}</button>`
            + (llmaCodeMode.canManageRoots ? `<button type="button" class="llma-project-open">${translate('Open existing folder')}</button>` : '') + '</div>';
    }

    /** A project is a single workspace; selecting it never grants additional folder access. */
    headerHtml(project) {
        let id = llmaEscapeHtml(project.id);
        let label = llmaEscapeHtml(project.label);
        let expanded = !this.collapsed.has(project.id);
        let newChat = project.available && !llmaThreadSelectMode
            ? `<button type="button" class="llma-project-new" aria-label="${llmaEscapeHtml(translate('New chat in project') + ' ' + project.label)}" title="${llmaEscapeHtml(translate('New chat in project'))}">+</button>` : '';
        return `<section class="llma-project-section" data-workspace-id="${id}"><div class="llma-project-header">`
            + `<button type="button" class="llma-project-toggle" aria-expanded="${expanded}" aria-label="${llmaEscapeHtml(translate(expanded ? 'Collapse project' : 'Expand project') + ' ' + project.label)}">`
            + `${expanded ? '▾' : '▸'} <svg class="llma-folder-icon" aria-hidden="true" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.5"><path d="M3 6a2 2 0 0 1 2-2h5l2 2h7a2 2 0 0 1 2 2v10a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2z"/></svg><span class="llma-project-name">${label}</span> <small>${project.threads.length}</small></button>${newChat}</div>`;
    }

    /** Start a project draft only after the existing navigation safeguards succeed. */
    async start(workspaceId) {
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
        let previousKey = `draft:code:${llmaCodeMode.pendingWorkspace || llmaCodeMode.workspaceId || 'user:default'}`;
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
        llmaCodeMode.restoreDraft();
        this.collapsed.delete(workspaceId);
        llmaRenderThreadList(LLMAState.threads);
    }

    /** New personal workspaces use the same creation endpoint as the composer. */
    async create() {
        let selection = await llmaCodeMode.newWorkspaceDialog();
        if (!selection) return;
        let reply = await llmaUserAction(() => llmaRequest('LLMAssistantCreateWorkspace', selection), translate('Could not make the project'));
        if (!reply) return;
        if (reply.warning) llmaShowToast(reply.warning, 'error');
        await llmaCodeMode.loadWorkspaces();
        llmaRenderThreadList(LLMAState.threads);
    }

    /** Bind the short-lived sidebar controls after each list render. */
    bind(list) {
        list.querySelector('.llma-project-create')?.addEventListener('click', () => this.create());
        list.querySelector('.llma-project-open')?.addEventListener('click', () => llmaCodeMode.openExistingFolder({ assign: false }));
        for (let section of list.querySelectorAll('.llma-project-section')) {
            let id = section.dataset.workspaceId;
            section.querySelector('.llma-project-toggle')?.addEventListener('click', () => {
                if (this.collapsed.has(id)) this.collapsed.delete(id); else this.collapsed.add(id);
                llmaRenderThreadList(LLMAState.threads);
                Array.from(list.querySelectorAll('.llma-project-section')).find(item => item.dataset.workspaceId == id)?.querySelector('.llma-project-toggle')?.focus({ preventScroll: true });
            });
            section.querySelector('.llma-project-new')?.addEventListener('click', () => this.start(id));
        }
    }
}

const llmaProjects = new LLMACodeProjects();
