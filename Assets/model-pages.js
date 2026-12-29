/** Local model names are paged. Keep the first page, the two selections and the remote providers in memory. */
class LLMAModelPages {
    /** Each lane owns a separate Select2 cursor. The roster and scan polling are shared. */
    constructor() {
        this.limit = 100;
        this.paged = false;
        this.scanning = false;
        this.timer = null;
        this.version = 0;
    }

    /** A scan can outlast startup polling. Continue until it finishes, without polling remote servers. */
    async load(opts) {
        let version = ++this.version;
        clearTimeout(this.timer);
        let selected = LLMAState.currentModel || LLMAState.settings?.currentModel || '';
        let compare = LLMAState.compareModelB || '';
        let localOnly = !!(opts.poll || opts.restore);
        let result = await llmaRequest('LLMAssistantGetModels', {
            localLimit: this.limit, selected, compare, refresh: !!opts.refresh, localOnly
        });
        if (version != this.version) {
            return null;
        }
        if (selected != (LLMAState.currentModel || LLMAState.settings?.currentModel || '') || compare != (LLMAState.compareModelB || '')) {
            // A selection made during a slow refresh takes precedence over the old response.
            return this.load(localOnly ? { restore: true } : {});
        }
        this.scanning = !!result.scanning;
        if (localOnly) {
            result.models.push(...LLMAState.availableModels.filter(m => m.provider != 'hartsy-local'));
        }
        // Older chats may name a later GGUF part. Preserve any exact match from another provider.
        const resolve = (id, canonical) => id && canonical && !result.models.some(m => m.id == id)
            && result.models.some(m => m.provider == 'hartsy-local' && m.id == canonical) ? canonical : id;
        const resolvedA = resolve(selected, result.selectedLocalId);
        const resolvedB = resolve(compare, result.compareLocalId);
        if (resolvedA != selected) LLMAState.currentModel = resolvedA;
        if (resolvedB != compare) LLMAState.compareModelB = resolvedB;
        if (result.scanning) {
            this.timer = setTimeout(() => llmaLoadModels({ poll: true }), 2000);
            // Don't tear down an open picker every two seconds. Search already sees newly discovered rows.
            let newlyFound = [selected, compare].some(id => id && result.models.some(m => m.id == id)
                && !LLMAState.availableModels.some(m => m.id == id));
            if (opts.poll && resolvedA == selected && resolvedB == compare && !newlyFound
                && LLMAState.availableModels.some(m => m.provider == 'hartsy-local')) {
                return null;
            }
        }
        this.paged = result.nextLocalOffset >= 0 || result.scanning;
        return result;
    }

    /** Select2 asks for one page per scroll. Use server cursors so sparse searches don't rescan earlier pages. */
    searchOptions(sel) {
        let offset = 0;
        return {
            delay: 180,
            data: params => ({ search: params.term || '', first: !params.page || params.page == 1 }),
            transport: (params, success, failure) => {
                let { search, first } = params.data;
                let cancelled = false;
                llmaRequest('LLMAssistantGetModels', {
                    localOnly: true, localLimit: this.limit, localOffset: first ? 0 : offset, search
                }).then(reply => {
                    if (cancelled) {
                        return;
                    }
                    offset = reply.nextLocalOffset;
                    let rows = reply.models;
                    if (first) {
                        let term = search.toLowerCase();
                        rows = LLMAState.availableModels.filter(m => m.provider != 'hartsy-local'
                            && (m.name || m.id).toLowerCase().includes(term)).concat(rows);
                    }
                    let choices = new Map();
                    for (let model of rows) {
                        if (!choices.has(model.id)) {
                            let placement = model.metadata?.placement;
                            let text = (model.name || model.id) + (placement ? ' · ' + llmaDeviceLabel(placement) : '');
                            choices.set(model.id, { id: model.id, text, title: llmaPlacementTitle(model), records: [] });
                        }
                        choices.get(model.id).records.push(model);
                    }
                    let results = [...choices.values()];
                    let empty = sel.querySelector('option[value=""]');
                    if (first && !search && empty) {
                        results.unshift({ id: '', text: empty.textContent });
                    }
                    success({ results, pagination: { more: offset >= 0 } });
                }).catch(error => {
                    if (!cancelled) {
                        failure(error);
                    }
                });
                return { abort: () => { cancelled = true; } };
            }
        };
    }

    /** Do not silently switch a saved model to the first file while discovery is still reaching it. */
    pending(sel, id, restoring = false) {
        if ((!this.scanning && !restoring) || !id || LLMAState.availableModels.some(m => m.id == id)) {
            return false;
        }
        let option = new Option(translate('Looking for model') + ' ' + id, id, true, true);
        option.disabled = true;
        sel.add(option);
        return true;
    }

    /** Save off-page device choices before the native change handler runs. */
    remember(records) {
        for (let model of records || []) {
            if (!LLMAState.availableModels.some(m => m.id == model.id && m.backend_id == model.backend_id)) {
                LLMAState.availableModels.push(model);
            }
        }
    }

    /** Read header and input capabilities only for the newly selected local model. */
    async details(id) {
        if (!LLMAState.availableModels.some(m => m.id == id && m.provider == 'hartsy-local')) {
            return;
        }
        try {
            let result = await llmaRequest('LLMAssistantGetModels', { localOnly: true, localLimit: 1, search: id, selected: id });
            if (id != LLMAState.currentModel && id != LLMAState.compareModelB) {
                return;
            }
            for (let item of result.models) {
                let row = LLMAState.availableModels.find(m => m.id == id && item.id == id && m.backend_id == item.backend_id);
                if (row) {
                    Object.assign(row, item);
                }
            }
            llmaUpdateModelStatus();
        }
        catch (error) {
            console.warn('Could not refresh model details', error);
        }
    }
}

let llmaModelPages = new LLMAModelPages();
