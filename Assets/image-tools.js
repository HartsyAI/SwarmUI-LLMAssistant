/**
 * Image generation settings: the default image model generate_image uses when nothing else names one, and
 * the most images one call may make. They live behind their own routes (LLMAssistantGetImageDefaults / LLMAssistantSetImageDefaults), not the
 * settings blob, because the limit is a server setting that needs llm_shared_write. The inputs are built by settings-forms.js; this file fills
 * them on first visit to Image generation and saves them with the other preferences.
 */
class LLMAImageTools {

    constructor() {
        this.clear();
    }

    /** Invalidate pending fetches and discard previous drafts before the next visit. */
    clear() {
        this.loaded = null;
        this.request = null;
    }

    get sharedChanged() {
        return this.changes().maxImages != null;
    }

    /** Fills the two inputs from the server (and the model suggestions from the installed models). Safe to call each time the dialog opens. */
    async load() {
        let model = document.getElementById('llma-s-image-default-model');
        let max = document.getElementById('llma-s-image-batch-max');
        if (!model || !max) {
            return;
        }
        this.loaded = null;
        model.disabled = true;
        model.replaceChildren();
        max.disabled = true;
        max.value = '';
        max.title = '';
        let request = this.request = {};
        let defaults;
        try {
            defaults = await llmaRequest('LLMAssistantGetImageDefaults', {});
        }
        catch (e) {
            if (this.request == request) {
                this.request = null;
                llmaShowToast('Could not load image defaults. Select Refresh model list to retry.', 'error');
            }
            return;
        }
        if (this.request != request) return;
        this.loaded = defaults;
        max.value = defaults.maxImages;
        max.max = defaults.hardMaxImages;
        max.disabled = !defaults.canWriteShared;
        max.title = defaults.canWriteShared ? '' : translate('Only an admin can change this limit.');
        await this.fillModels(model, defaults);
    }

    /** Reload model names without resetting the user's in-progress model choice or the shared limit. */
    async refresh() {
        let button = document.getElementById('llma-reload-image-models');
        let select = document.getElementById('llma-s-image-default-model');
        button.disabled = true;
        try {
            if (!this.loaded) {
                if (!this.request) await this.load();
            }
            else if (!select.disabled) {
                await this.fillModels(select, this.loaded, true);
            }
        }
        finally {
            button.disabled = false;
        }
    }

    /** Cache the catalog in the selector for this visit, preserving any unlisted model. */
    async fillModels(select, defaults, refresh = false) {
        let names = [];
        let failed = false;
        try {
            // Names only, 100 a page, with where the next page starts in each answer: up to 2,000 models are read.
            let offset = 0;
            for (let page = 0; page < 20; page++) {
                let reply = await llmaRequest('LLMAssistantListImageModels', { limit: 100, offset: offset, namesOnly: true });
                if (this.loaded != defaults) return;
                names.push(...(reply.models || []).map(m => m.name));
                if (reply.nextOffset == null) {
                    break;
                }
                offset = reply.nextOffset;
            }
        }
        catch (e) {
            failed = true;
        }
        if (this.loaded != defaults) return;
        if (failed && refresh) {
            llmaShowToast('Could not refresh image models. The previous list is still available.', 'error');
            return;
        }
        select.disabled = false;
        let saved = refresh ? select.value : defaults.personalDefaultModel || '';
        if (saved && !names.includes(saved)) {
            names.push(saved);
        }
        let none = defaults.sharedDefaultModel ? `${translate('(shared default)')}: ${defaults.sharedDefaultModel}` : translate('(none)');
        let note = failed ? `<option value="" disabled>${escapeHtml(translate('(the model list could not be loaded)'))}</option>` : '';
        select.innerHTML = `<option value="">${escapeHtml(none)}</option>` + note + names.map(n => `<option value="${escapeHtml(n)}">${escapeHtml(n)}</option>`).join('');
        select.value = saved;
        if (typeof autoSelectWidth == 'function') {
            autoSelectWidth(select);
        }
    }

    /** Do not treat the empty selector as a request to clear the saved model while it is loading. */
    get dirty() {
        return Object.keys(this.changes()).length > 0;
    }

    changes() {
        let model = document.getElementById('llma-s-image-default-model');
        let max = document.getElementById('llma-s-image-batch-max');
        if (!model || !max || !this.loaded) {
            return {};
        }
        let body = {};
        let wanted = model.value.trim();
        if (!model.disabled && wanted != (this.loaded.personalDefaultModel || '')) {
            body.defaultModel = wanted;
        }
        let count = parseInt(max.value, 10);
        if (!max.disabled && Number.isFinite(count) && count != this.loaded.maxImages) {
            body.maxImages = count;
        }
        return body;
    }

    async save() {
        let model = document.getElementById('llma-s-image-default-model');
        let max = document.getElementById('llma-s-image-batch-max');
        let body = this.changes();
        if (Object.keys(body).length == 0) {
            return true;
        }
        let reply = await llmaUserAction(() => llmaRequest('LLMAssistantSetImageDefaults', body), translate('Could not save the image defaults'));
        if (!reply) {
            return false;
        }
        Object.assign(this.loaded, reply);
        if (!model.disabled) model.value = reply.personalDefaultModel || '';
        if (typeof autoSelectWidth == 'function') {
            autoSelectWidth(model);
        }
        max.value = reply.maxImages;
        return true;
    }
}

let llmaImageTools = new LLMAImageTools();
