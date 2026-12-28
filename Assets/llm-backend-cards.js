/**
 * Organizes the LLM backend cards that core renders under Server > Backends, without replacing core code:
 * - Groups each card's fields into Basics, Memory and Advanced sections, each with a link to its guide in the README.
 * - Shows plain labels, with the saved name and a guide link in each tooltip. Saved names never change.
 * - Relists GPU when the local card's Device changes, from LLMAssistantListGpus, and greys out what the device ignores.
 * - Offers the server's own models for Default Model, from LLMAssistantListBackendModels.
 * - Keeps a saved value a dropdown does not list, so the next Save does not overwrite it.
 * Core rebuilds a card when it is saved or its settings change, so a MutationObserver re-runs this. An organized card gets no writes.
 */
class LLMBackendCards {

    /** Sets up the card layouts. */
    constructor() {
        this.guideRoot = 'https://github.com/HartsyAI/SwarmUI-LLMAssistant#';
        this.localType = 'llmassistant-hartsy-local';
        this.openaiType = 'llmassistant-openai';
        /**
         * Per backend type: sections in card order (Basics starts open, the others open by themselves when a field in them is not
         * at its default), then the label, default and number limits per saved field name.
         */
        this.layouts = {
            'llmassistant-hartsy-local': {
                sections: [
                    { key: 'basics', title: 'Basics', guide: 'local-engine-basics', fields: ['Device', 'GPUDeviceId', 'VramMode'] },
                    { key: 'memory', title: 'Memory', guide: 'local-engine-memory', fields: ['Placement', 'LowVramQuant', 'WeightPrecision', 'StreamingTextMiB', 'AlwaysFreeMemory', 'EvictBelowGb', 'ReuseConversationPrefix'] },
                    { key: 'routes', title: 'Devices and offload', guide: 'devices-and-offload', fields: ['AllowedGpus', 'AllowMultiGpu', 'AllowCpuOffload', 'AllowCpuCompute', 'AllowCpuFallback', 'AllowStorageOffload', 'AllowExpertPrefetch'] },
                    { key: 'limits', title: 'Memory limits', guide: 'memory-limits', fields: ['VramReserve', 'RamReserve', 'VramLimit', 'RamLimit', 'ExpertCacheVram', 'ExpertCacheRam'] },
                    { key: 'advanced', title: 'Advanced', guide: 'local-engine-advanced', fields: ['SamplingSource', 'ReasoningEffort', 'ChatTitles', 'RepetitionPenalty', 'TopK', 'MinP', 'GraphDecode', 'SpeculativeDecode', 'RecurrentLoops', 'VideoFps', 'VideoMaxFrames'] }
                ],
                fields: {
                    Device: { label: 'Device', default: 'auto' },
                    GPUDeviceId: { label: 'GPU', default: '0' },
                    VramMode: { label: 'VRAM Mode', default: 'Auto' },
                    Placement: { label: 'Placement', default: 'auto' },
                    AllowedGpus: { label: 'Allowed GPUs', default: '' },
                    AllowMultiGpu: { label: 'Allow Multiple GPUs', default: 'true' },
                    AllowCpuOffload: { label: 'Allow CPU Offload', default: 'true' },
                    AllowCpuCompute: { label: 'Allow CPU Compute', default: 'true' },
                    AllowCpuFallback: { label: 'Allow CPU Fallback', default: 'true' },
                    AllowStorageOffload: { label: 'Allow Storage Offload', default: 'true' },
                    AllowExpertPrefetch: { label: 'Allow Expert Prefetch', default: 'true' },
                    VramReserve: { label: 'VRAM Reserve', default: '' },
                    RamReserve: { label: 'RAM Reserve', default: '' },
                    VramLimit: { label: 'VRAM Limit', default: '' },
                    RamLimit: { label: 'RAM Limit', default: '' },
                    ExpertCacheVram: { label: 'Expert Cache VRAM', default: '' },
                    ExpertCacheRam: { label: 'Expert Cache RAM', default: '' },
                    LowVramQuant: { label: 'Keep Weights Compressed', default: 'false' },
                    StreamingTextMiB: { label: 'CPU Streaming Budget (MiB)', default: '0' },
                    WeightPrecision: { label: 'Weight Precision (MOSS-VL folders)', default: 'native' },
                    AlwaysFreeMemory: { label: 'Unload After Each Reply', default: 'false' },
                    EvictBelowGb: { label: 'Free RAM Floor (GB)', default: '0', min: 0, max: 1024, step: 1 },
                    ReuseConversationPrefix: { label: 'Reuse Chat Memory', default: 'true' },
                    SamplingSource: { label: 'Sampling From', default: 'backend' },
                    ReasoningEffort: { label: 'Reasoning Effort', default: 'default' },
                    ChatTitles: { label: 'Chat Titles', default: 'first-message' },
                    RepetitionPenalty: { label: 'Repetition Penalty', default: '1.1', min: 0, max: 2, step: 0.05 },
                    TopK: { label: 'Top K', default: '40', min: 0, max: 200, step: 1 },
                    MinP: { label: 'Min P', default: '0', min: 0, max: 1, step: 0.01 },
                    GraphDecode: { label: 'Graph Decode', default: 'false' },
                    SpeculativeDecode: { label: 'Speculative Decode', default: 'false' },
                    RecurrentLoops: { label: 'Default Loops', default: '0' },
                    VideoFps: { label: 'Video Frames Per Second', default: '1', min: 0.1, max: 30, step: 0.1 },
                    VideoMaxFrames: { label: 'Video Max Frames', default: '256', min: 1, max: 1024, step: 1 }
                }
            },
            'llmassistant-openai': {
                sections: [
                    { key: 'basics', title: 'Basics', guide: 'remote-openai-compatible-settings', fields: ['Address', 'AuthorizationHeader', 'DefaultModel'] },
                    { key: 'advanced', title: 'Advanced', guide: 'remote-openai-compatible-settings', fields: ['AllowIdle', 'ConnectionAttemptTimeoutSeconds', 'OtherHeaders', 'TokenLimitParameter', 'ThinkingControl'] }
                ],
                fields: {
                    Address: { label: 'Address', default: '' },
                    AuthorizationHeader: { label: 'Authorization Header', default: '' },
                    DefaultModel: { label: 'Default Model', default: '' },
                    AllowIdle: { label: 'Allow Idle', default: 'false' },
                    ConnectionAttemptTimeoutSeconds: { label: 'Connect Timeout (seconds)', default: '30', min: 1, max: 600, step: 1 },
                    OtherHeaders: { label: 'Other Headers', default: '' },
                    ThinkingControl: { label: 'Thinking Control', default: 'disabled' },
                    TokenLimitParameter: { label: 'Token Limit Field', default: 'auto' }
                }
            }
        };
        /** LLMAssistantListGpus answers by Device and Allowed GPUs. Null marks a failed request. */
        this.gpuLists = {};
        /** Device values with a GPU list request in flight. */
        this.gpuPending = {};
        /** LLMAssistantListBackendModels answers by "backendId:modcount", so a saved change of address asks again. */
        this.modelLists = {};
        /** Model list keys with a request in flight. */
        this.modelPending = {};
        /** Sections the user opened or closed, by backend id and section key, so a rebuilt card keeps them. */
        this.openState = {};
        /** Reentrancy guard so our own DOM writes don't recurse through the MutationObserver. */
        this.enhancing = false;
    }

    /** Hooks core's re-render points. Called once the session is ready. */
    init() {
        if (typeof backendsRevisedCallbacks == 'undefined') {
            return;
        }
        backendsRevisedCallbacks.push(() => this.enhanceAllCards());
        let list = document.getElementById('backends_list');
        if (list) {
            new MutationObserver(() => this.onListMutated()).observe(list, { childList: true, subtree: true });
        }
        document.addEventListener('change', e => this.onFieldChanged(e));
        let tabButton = document.getElementById('serverbackendstabbutton');
        if (tabButton) {
            // Each visit asks again, so a key added in the User tab since then shows up without a page reload.
            tabButton.addEventListener('click', () => this.refreshModelLists());
        }
        this.enhanceAllCards();
    }

    /** Drops the cached model lists and asks again for every organized remote card. */
    refreshModelLists() {
        this.modelLists = {};
        if (typeof backends_loaded == 'undefined') {
            return;
        }
        for (let cardBody of document.querySelectorAll('.llma-card-organized')) {
            let backend = backends_loaded[cardBody.dataset.llmaBackendId];
            if (backend && cardBody.dataset.llmaType != this.localType) {
                this.applyModelList(cardBody, backend, true);
            }
        }
    }

    /** Re-runs enhancement after core changes the backends list, guarding against our own writes. */
    onListMutated() {
        if (this.enhancing) {
            return;
        }
        this.enhancing = true;
        try {
            this.enhanceAllCards();
        }
        finally {
            this.enhancing = false;
        }
    }

    /** A separate local backend may still be waiting after startup. Leave its controls and settings alone. */
    showLocalHint(backend) {
        let body = document.getElementById(`backend-card-${backend.id}`)?.querySelector('.card-body');
        if (!body) {
            return;
        }
        let hint = body.querySelector('.llma-local-hint');
        if (!backend.enabled || backend.status != 'waiting') {
            hint?.remove();
        }
        else if (!hint) {
            hint = createDiv(null, 'llma-local-hint alert alert-info py-2');
            hint.textContent = translate('For LLM Assistant, use LLM: Local (HartsyInference GGUF) with Show Advanced off. If you added this separate backend by mistake, switch it off and restart SwarmUI.');
            body.prepend(hint);
        }
    }

    /** Organizes each newly rendered LLM card. */
    enhanceAllCards() {
        if (typeof backends_loaded == 'undefined') {
            return;
        }
        for (let backend of Object.values(backends_loaded)) {
            let layout = this.layouts[backend.type];
            if (!layout) {
                if (backend.features?.includes('local_llm') && backend_types[backend.type]?.is_standard == false) {
                    this.showLocalHint(backend);
                }
                continue;
            }
            let cardBody = document.getElementById(`backend-card-${backend.id}`)?.querySelector('.card-body');
            if (!cardBody || cardBody.classList.contains('llma-card-organized')) {
                continue;
            }
            cardBody.classList.add('llma-card-organized');
            cardBody.dataset.llmaType = backend.type;
            cardBody.dataset.llmaBackendId = backend.id;
            this.keepSavedValues(cardBody, backend);
            this.organize(cardBody, backend, layout);
            if (backend.type == this.localType) {
                this.applyGpuList(cardBody);
            }
            else {
                this.prepareModelField(cardBody, backend);
                // Core renders the cards hidden at page load; ask the providers only once a card can be seen or the tab opens.
                this.applyModelList(cardBody, backend, cardBody.offsetParent != null);
            }
            this.applyRules(cardBody);
        }
    }

    /** Relists GPU when the local card's Device changes, and rechecks which fields apply after any edit on an LLM card. */
    onFieldChanged(e) {
        let name = e.target?.dataset?.name;
        let cardBody = e.target?.closest ? e.target.closest('.llma-card-organized') : null;
        if (!name || !cardBody) {
            return;
        }
        if (['Device', 'AllowedGpus', 'GPUDeviceId'].includes(name) && cardBody.dataset.llmaType == this.localType) {
            // Keep explicit pins when editing a restricted list, including conflicts the user must resolve.
            cardBody.dataset.llmaGpuReset = name == 'Device' && !this.valueOf(cardBody, 'AllowedGpus').trim();
            this.applyGpuList(cardBody);
        }
        this.applyRules(cardBody);
    }

    /**
     * Core shows a dropdown whose saved value is not one of its options with the first option selected, and the next Save writes
     * that back. Adds the saved value as its own option instead, so nothing changes unless the user picks.
     */
    keepSavedValues(cardBody, backend) {
        for (let select of cardBody.querySelectorAll('select[data-name]')) {
            let saved = backend.settings?.[select.dataset.name];
            if (saved == null || `${saved}` == '') {
                continue;
            }
            this.selectOrAdd(select, `${saved}`);
        }
    }

    /** Selects a value, adding it as "(saved value)" when the dropdown does not list it. */
    selectOrAdd(select, value) {
        let listed = false;
        for (let option of select.options) {
            if (option.value == value) {
                listed = true;
            }
        }
        if (!listed) {
            let option = document.createElement('option');
            option.value = value;
            option.innerText = `${value} (${translate('saved value')})`;
            select.appendChild(option);
        }
        select.value = value;
    }

    /** Moves the fields into sections with plain labels. Each input keeps its id and data-name, so core's Edit and Save work unchanged. */
    organize(cardBody, backend, layout) {
        let rows = {};
        for (let child of [...cardBody.children]) {
            let input = child.querySelector('[data-name]');
            if (input) {
                rows[input.dataset.name] = child;
            }
        }
        for (let section of layout.sections) {
            let members = [];
            for (let name of section.fields) {
                if (rows[name]) {
                    members.push(rows[name]);
                }
            }
            if (members.length == 0) {
                continue;
            }
            let box = createDiv(null, `llma-card-section llma-card-section-${section.key}`);
            let header = createDiv(null, 'llma-card-section-header');
            let caret = document.createElement('span');
            caret.className = 'llma-card-section-caret';
            let title = document.createElement('span');
            title.className = 'llma-card-section-title';
            title.innerText = translate(section.title);
            header.appendChild(caret);
            header.appendChild(title);
            header.appendChild(this.makeGuideLink(section.guide, 'Guide'));
            let body = createDiv(null, 'llma-card-section-body');
            box.appendChild(header);
            box.appendChild(body);
            // Anchor before moving anything: a row moved into the body is no longer in the card to anchor against.
            members[0].before(box);
            for (let row of members) {
                this.relabel(row, layout, section.guide);
                body.appendChild(row);
            }
            let stateKey = `${backend.id}:${section.key}`;
            let open = this.openState[stateKey];
            if (open == null) {
                open = section.key == 'basics' || this.hasChangedField(section, layout, backend);
            }
            this.setOpen(box, open);
            header.addEventListener('click', () => {
                let opening = body.style.display == 'none';
                this.openState[stateKey] = opening;
                this.setOpen(box, opening);
            });
        }
    }

    /** Whether any field in a section is saved at something other than its default. */
    hasChangedField(section, layout, backend) {
        for (let name of section.fields) {
            let saved = backend.settings?.[name];
            let info = layout.fields[name];
            if (saved != null && info && `${saved}` != info.default) {
                return true;
            }
        }
        return false;
    }

    /** Opens or closes a section. */
    setOpen(box, open) {
        box.querySelector('.llma-card-section-body').style.display = open ? 'block' : 'none';
        box.querySelector('.llma-card-section-caret').innerText = open ? '▼' : '▶';
    }

    /** Shows a field's plain label, puts its saved name in the tooltip header, adds a guide link under the tooltip, and sets number limits. */
    relabel(row, layout, guide) {
        let input = row.querySelector('[data-name]');
        let name = input.dataset.name;
        let info = layout.fields[name];
        if (!info) {
            return;
        }
        for (let span of row.querySelectorAll('.auto-input-name .translate')) {
            if (span.dataset.pretranslated == name) {
                span.dataset.pretranslated = info.label;
                span.innerText = translate(info.label);
            }
        }
        if (info.step != null && input.type == 'number') {
            input.min = info.min;
            input.max = info.max;
            input.step = info.step;
        }
        let pop = row.querySelector('.sui-popover');
        if (!pop) {
            return;
        }
        // textContent, not innerText: innerText reads empty while the popover is hidden.
        let bold = pop.querySelector('b');
        if (bold && bold.textContent == name) {
            bold.textContent = info.label;
            // Core follows the name with its input type; the saved name is more use there, since the logs and guides use it.
            let after = bold.nextSibling;
            if (after && after.nodeType == Node.TEXT_NODE) {
                after.textContent = ` (${name}):`;
            }
        }
        pop.appendChild(document.createElement('br'));
        pop.appendChild(this.makeGuideLink(guide, 'Read more in the guide'));
    }

    /** A link to a README section that opens in a new tab, without toggling the section header it sits in. */
    makeGuideLink(anchor, text) {
        let link = document.createElement('a');
        link.className = 'llma-card-guide-link';
        link.href = `${this.guideRoot}${anchor}`;
        link.target = '_blank';
        link.rel = 'noopener noreferrer';
        link.innerText = translate(text);
        link.addEventListener('click', e => e.stopPropagation());
        return link;
    }

    /** Apply only the answer matching the card's current settings, including after a late response. */
    applyGpuList(cardBody) {
        let device = cardBody.querySelector('[data-name="Device"]');
        let gpu = cardBody.querySelector('[data-name="GPUDeviceId"]');
        if (!device || !gpu || gpu.tagName != 'SELECT') {
            return;
        }
        let allowed = this.valueOf(cardBody, 'AllowedGpus').trim();
        let key = JSON.stringify([device.value, allowed]);
        if (!(key in this.gpuLists)) {
            this.requestGpuList(key, device.value, allowed);
        }
        let list = this.gpuLists[key];
        if (!list && !allowed && !gpu.dataset.llmaSig) {
            // The initial unrestricted card already has the server's choices.
            return;
        }
        let values = list?.values || [];
        let names = list?.names || [];
        let reset = cardBody.dataset.llmaGpuReset == 'true';
        if (list) {
            delete cardBody.dataset.llmaGpuReset;
        }
        // A retained out-of-list pin disappears as soon as the user chooses a legal value.
        let signature = JSON.stringify([values, names, values.includes(gpu.value) ? null : gpu.value]);
        if (gpu.dataset.llmaSig != signature) {
            let current = gpu.value;
            this.fillSelect(gpu, values, names);
            gpu.dataset.llmaSig = signature;
            if (reset && values.length && !values.includes(current)) {
                gpu.value = values[0];
            }
            else {
                this.selectOrAdd(gpu, current);
            }
        }
        let index = values.indexOf(gpu.value);
        cardBody.dataset.llmaKind = list?.kinds?.[index] || list?.kind || (device.value == 'auto' ? '' : device.value);
        cardBody.dataset.llmaSplitRestricted = list?.allows_cuda_split === false;
        cardBody.dataset.llmaGpuIssue = list?.reason || (list === null ? 'Could not check the GPU list.'
            : list?.kinds && index < 0 ? 'Selected GPU is outside Allowed GPUs. Choose a permitted GPU or edit the list.' : '');
        this.applyRules(cardBody);
    }

    /** Fetches the choices once per Device and Allowed GPUs combination. */
    requestGpuList(key, deviceValue, allowed) {
        if (this.gpuPending[key]) {
            return;
        }
        this.gpuPending[key] = true;
        let update = data => {
            this.gpuPending[key] = false;
            this.gpuLists[key] = data;
            for (let cardBody of document.querySelectorAll(`.llma-card-organized[data-llma-type="${this.localType}"]`)) {
                this.applyGpuList(cardBody);
            }
        };
        genericRequest('LLMAssistantListGpus', { device: deviceValue, allowed_gpus: allowed }, update, 0, e => {
            update(null);
            console.warn(`[LLMAssistant] Could not list GPUs for Device '${deviceValue}': ${e}`);
        });
    }

    /** Turns the OpenAI card's Default Model box into a one-line input that can suggest the server's models while still taking any name. */
    prepareModelField(cardBody, backend) {
        if (backend.type != this.openaiType) {
            return;
        }
        let field = cardBody.querySelector('[data-name="DefaultModel"]');
        if (!field || field.tagName != 'TEXTAREA') {
            return;
        }
        // A textarea cannot take a suggestion list; a one-line input with the same id, data-name and value saves the same way.
        let input = document.createElement('input');
        input.type = 'text';
        input.id = field.id;
        input.dataset.name = field.dataset.name;
        input.className = 'auto-text llma-card-suggest-input';
        input.placeholder = field.placeholder;
        input.value = field.value;
        input.disabled = field.disabled;
        input.autocomplete = 'off';
        let list = document.createElement('datalist');
        list.id = `${input.id}_suggestions`;
        input.setAttribute('list', list.id);
        field.replaceWith(input);
        input.after(list);
    }

    /**
     * Fills Default Model from a cached LLMAssistantListBackendModels answer, as suggestions on a text box or the options of a
     * dropdown. With nothing cached, asks the server only when mayAsk is set.
     */
    applyModelList(cardBody, backend, mayAsk) {
        let key = `${backend.id}:${backend.modcount}`;
        if (!(key in this.modelLists)) {
            if (mayAsk) {
                this.requestModelList(backend.id, key);
            }
            return;
        }
        let list = this.modelLists[key];
        let field = cardBody.querySelector('[data-name="DefaultModel"]');
        // An empty list (no key, server offline) leaves the field as core rendered it.
        if (!list || !field || list.values.length == 0) {
            return;
        }
        if (field.tagName == 'SELECT') {
            let current = field.value;
            this.fillSelect(field, list.values, list.names);
            this.selectOrAdd(field, current);
            return;
        }
        let datalist = document.getElementById(field.getAttribute('list'));
        let signature = JSON.stringify([list.values, list.names]);
        if (datalist && datalist.dataset.llmaSig != signature) {
            datalist.innerHTML = '';
            datalist.dataset.llmaSig = signature;
            for (let i = 0; i < list.values.length; i++) {
                let option = document.createElement('option');
                option.value = list.values[i];
                if (list.names[i] != list.values[i]) {
                    option.label = list.names[i];
                }
                datalist.appendChild(option);
            }
        }
    }

    /** Fetches one backend's model choices once per saved state of its card, then fills its Default Model. */
    requestModelList(backendId, key) {
        if (this.modelPending[key]) {
            return;
        }
        this.modelPending[key] = true;
        genericRequest('LLMAssistantListBackendModels', { 'backend_id': backendId }, data => {
            this.modelPending[key] = false;
            this.modelLists[key] = data;
            if (data.reason) {
                console.log(`[LLMAssistant] Default Model list for backend ${backendId} is unavailable: ${data.reason}`);
            }
            let backend = backends_loaded[backendId];
            let cardBody = document.getElementById(`backend-card-${backendId}`)?.querySelector('.llma-card-organized');
            if (backend && cardBody) {
                this.applyModelList(cardBody, backend, false);
            }
        }, 0, e => {
            this.modelPending[key] = false;
            this.modelLists[key] = null;
            console.warn(`[LLMAssistant] Could not list models for backend ${backendId}, so Default Model stays as it is: ${e}`);
        });
    }

    /** Replaces a dropdown's options. */
    fillSelect(select, values, names) {
        select.innerHTML = '';
        for (let i = 0; i < values.length; i++) {
            let option = document.createElement('option');
            option.value = values[i];
            option.innerText = names[i];
            select.appendChild(option);
        }
    }

    /** Greys out the local card's fields that the chosen Device or other settings make unused, with the reason on hover. */
    applyRules(cardBody) {
        if (cardBody.dataset.llmaType != this.localType) {
            return;
        }
        let kind = cardBody.dataset.llmaKind || '';
        let vramMode = this.valueOf(cardBody, 'VramMode');
        let alwaysFree = cardBody.querySelector('[data-name="AlwaysFreeMemory"]')?.checked == true;
        this.setInactive(cardBody, 'GPUDeviceId', kind == 'cpu', 'Not used on CPU.');
        this.setInactive(cardBody, 'StreamingTextMiB', kind != '' && kind != 'cpu', 'Applies to CPU backends only.');
        this.setInactive(cardBody, 'GraphDecode', kind != '' && kind != 'cuda', 'Only used with CUDA (NVIDIA).');
        // A forced placement remains binding after switching Device. Keep the control editable.
        let placement = this.valueOf(cardBody, 'Placement').toLowerCase();
        let issue = cardBody.dataset.llmaGpuIssue || this.placementIssue(cardBody, kind, placement);
        let warning = cardBody.querySelector('.llma-device-warning');
        if (issue) {
            if (!warning) {
                warning = createDiv(null, 'llma-device-warning alert alert-warning py-2');
                cardBody.prepend(warning);
            }
            warning.textContent = translate(issue);
        }
        else {
            warning?.remove();
        }
        // MOSS-VL keeps its weights packed on Vulkan too; every other model needs CUDA for it.
        this.setInactive(cardBody, 'LowVramQuant', kind == 'cpu', 'Needs a GPU: CUDA (NVIDIA), or Vulkan for MOSS-VL.');
        this.setInactive(cardBody, 'WeightPrecision', kind == 'cpu', 'Only used when a MOSS-VL checkpoint folder loads on a GPU.');
        this.setInactive(cardBody, 'ReuseConversationPrefix', alwaysFree || vramMode == 'Aggressive' || vramMode == 'Maximum',
            'Not used while Unload After Each Reply is on, or with VRAM Mode Aggressive or Maximum.');
    }

    /** Flag conflicts between explicit settings. The engine still decides which models fit. */
    placementIssue(cardBody, kind, placement) {
        if (kind == 'cpu' && ['gpu', 'split', 'offload'].includes(placement)
            || kind == 'vulkan' && ['split', 'offload'].includes(placement)) {
            return 'This device cannot use the selected placement. Set Placement to Auto or change Device.';
        }
        let disabled = name => cardBody.querySelector(`[data-name="${name}"]`)?.checked === false;
        if (placement == 'split' && disabled('AllowMultiGpu')) {
            return 'Split requires more than one GPU. Turn on Allow Multiple GPUs or set Placement to Auto.';
        }
        if (placement == 'split' && cardBody.dataset.llmaSplitRestricted == 'true') {
            return 'Split requires at least two CUDA devices in Allowed GPUs. Edit the list or set Placement to Auto.';
        }
        if (placement == 'offload' && disabled('AllowCpuOffload')) {
            return 'Offloaded experts need host memory. Turn on Allow CPU Offload or set Placement to Auto.';
        }
        if (kind == 'cpu' && disabled('AllowCpuCompute')) {
            return 'Turn on Allow CPU Compute or select an available GPU.';
        }
        if (kind == 'cpu' && this.valueOf(cardBody, 'Device') == 'auto' && disabled('AllowCpuFallback')) {
            return 'Auto found only the CPU. Turn on Allow CPU Fallback or select Device CPU explicitly.';
        }
        return '';
    }

    /** Greys out one field's row, explaining why in its hover text. The field stays editable, so a saved value can still change. */
    setInactive(cardBody, name, inactive, reason) {
        let row = cardBody.querySelector(`[data-name="${name}"]`)?.closest('.auto-input');
        if (!row) {
            return;
        }
        row.classList.toggle('llma-card-inactive', inactive);
        row.title = inactive ? translate(reason) : '';
    }

    /** The current value of one field on a card, or an empty string. */
    valueOf(cardBody, name) {
        return cardBody.querySelector(`[data-name="${name}"]`)?.value || '';
    }
}

let llmBackendCards = new LLMBackendCards();

if (typeof sessionReadyCallbacks != 'undefined') {
    sessionReadyCallbacks.push(() => llmBackendCards.init());
}
