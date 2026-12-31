/** One searchable section list. On narrow screens the same list replaces the detail pane. */
class LLMASettingsNavigation {
    setup(page) {
        this.page = page;
        this.nav = page.querySelector('.llma-preferences-nav');
        this.toggle = page.querySelector('#llma-nav-toggle');
        this.search = page.querySelector('#llma-settings-search');
        this.title = page.querySelector('#llma-section-title');
        this.tabs = Array.from(this.nav.querySelectorAll('.llma-modal-tab'));
        window.addEventListener('resize', () => this.fit());
        this.toggle.addEventListener('click', () => this.showList(!this.page.classList.contains('llma-list-open')));
        this.search.addEventListener('input', () => this.filter());
        this.search.addEventListener('keydown', e => {
            if (e.key == 'Enter' || e.key == 'ArrowDown') {
                e.preventDefault();
                let query = this.search.value.trim().toLowerCase();
                let matches = this.tabs.filter(tab => !tab.hidden);
                let first = matches.find(tab => tab.textContent.toLowerCase() == query || tab.dataset.tab == query)
                    || matches.find(tab => tab.textContent.toLowerCase().startsWith(query)) || matches[0];
                if (e.key == 'Enter') {
                    first?.click();
                }
                else {
                    matches[0]?.focus();
                }
            }
        });
        for (let tab of this.tabs) {
            tab.addEventListener('click', () => this.select(tab));
        }
    }

    /** Keep keyboard access to the first match even if the current section is filtered out. */
    filter() {
        let query = this.search.value.trim().toLowerCase();
        for (let tab of this.tabs) {
            let keywords = [tab.textContent, tab.dataset.tab, tab.dataset.search, tab.closest('.llma-nav-group').firstElementChild.textContent];
            tab.hidden = !keywords.join(' ').toLowerCase().includes(query);
        }
        for (let group of this.nav.querySelectorAll('.llma-nav-group')) {
            group.hidden = !group.querySelector('button:not([hidden])');
        }
        this.nav.querySelector('.llma-nav-empty').hidden = this.tabs.some(tab => !tab.hidden);
        let target = this.tabs.find(tab => !tab.hidden && tab.classList.contains('active')) || this.tabs.find(tab => !tab.hidden);
        for (let tab of this.tabs) tab.tabIndex = tab == target ? 0 : -1;
    }

    focusSearch() {
        if (this.toggle.offsetParent) this.showList(true);
        this.search.focus();
        this.search.select();
    }

    showList(open) {
        this.page.classList.toggle('llma-list-open', open);
        this.toggle.setAttribute('aria-expanded', String(open));
        if (open) this.search.focus();
        else if (this.toggle.offsetParent) this.toggle.focus();
    }

    /** Clear a filter or leave the mobile section list before leaving the page. */
    back() {
        if (this.search.value) {
            this.search.value = '';
            this.filter();
            this.search.focus();
            return;
        }
        if (this.page.classList.contains('llma-list-open')) this.showList(false);
        else llmaCloseSettings();
    }

    /** Swarm's tab can extend below the viewport by the height of its wrapping navigation. */
    fit() {
        if (!this.page.offsetParent) return;
        let top = Math.max(0, this.page.getBoundingClientRect().top);
        this.page.style.maxHeight = `calc(100dvh - ${top}px)`;
    }

    open() {
        this.opener = document.activeElement;
        llmaCloseAllPopovers();
        this.chatPanes = this.page.parentElement.querySelectorAll(':scope > :is(.llma-sidebar, .llma-splitbar, .llma-main, .llma-asst-panel):not([inert])');
        for (let pane of this.chatPanes) pane.inert = true;
        this.page.parentElement.classList.add('llma-managing');
        this.page.style.display = '';
        this.fit();
        this.select(this.tabs.find(tab => tab.classList.contains('active')), true);
        document.getElementById('llma-settings-close').focus({ preventScroll: true });
    }

    close() {
        this.page.style.display = 'none';
        this.page.parentElement.classList.remove('llma-managing');
        for (let pane of this.chatPanes || []) pane.inert = false;
        this.chatPanes = null;
        let back = this.opener?.isConnected && this.opener.offsetParent ? this.opener : document.getElementById('llma-settings-btn');
        back?.focus({ preventScroll: true });
    }

    select(tab, opening = false) {
        if (!tab) return;
        let same = tab.classList.contains('active');
        if (!same && this.nav.querySelector('[data-tab="memory"].active')) {
            if (!llmaMemorySettings.canLeaveEdit()) return;
            llmaMemorySettings.discardEdit();
        }
        if (!same && (llmaAsstEditorIsOpen() || llmaToolEditorIsOpen())) {
            let dirty = llmaToolEditorIsOpen() ? llmaToolDraftDirty() : llmaAssistantEditorDirty();
            if (dirty && !confirm(translate('Discard unsaved changes?'))) return;
            document.getElementById('llma-asst-editor').style.display = 'none';
            document.getElementById('llma-tool-editor').style.display = 'none';
        }
        for (let button of this.tabs) {
            let active = button == tab;
            button.classList.toggle('active', active);
            button.setAttribute('aria-selected', String(active));
            document.getElementById('llma-settings-' + button.dataset.tab).style.display = active ? '' : 'none';
        }
        this.title.textContent = tab.textContent;
        this.search.value = '';
        this.filter();
        this.showList(false);
        this.page.querySelector('.llma-modal-body').scrollTop = 0;
        if (!opening && this.toggle.offsetParent) {
            this.title.focus({ preventScroll: true });
        }
        if (tab.offsetParent) {
            let bounds = tab.getBoundingClientRect();
            let navBounds = this.nav.getBoundingClientRect();
            if (bounds.bottom > navBounds.bottom) this.nav.scrollTop += bounds.bottom - navBounds.bottom;
            else if (bounds.top < navBounds.top) this.nav.scrollTop += bounds.top - navBounds.top;
        }
        if (!same || opening) this.load(tab.dataset.tab);
        llmaUpdateSettingsFooter();
    }

    /** Never rebuild a draft when returning to an editor or fetch the image catalog while editing chat defaults. */
    load(section) {
        switch (section) {
            case 'images': if (!llmaImageTools.request) llmaImageTools.load(); break;
            case 'tools': llmaLoadTools(); break;
            case 'hooks': llmaHooks.load(); break;
            case 'mcp': llmaMcp.load(); break;
            case 'skills': llmaSkillsSettings.load(); break;
            case 'prompt-styles': llmaPromptStyles.load(); break;
            case 'schedules': llmaSchedulesSettings.load(); break;
            case 'knowledge': llmaKnowledgeSettings.load(); break;
            case 'memory': llmaMemorySettings.load(); break;
            case 'usage': llmaUsageSettings.load(); break;
            case 'models': llmaContextProfiles.load(); break;
        }
    }
}

let llmaSettingsNavigation = new LLMASettingsNavigation();
