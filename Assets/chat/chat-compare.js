/* ================================================================
   LLM Assistant - chat/chat-compare.js
   Side-by-side model comparison ("compare mode").

   One user prompt is fanned out to two models. Both replies stream
   concurrently over ONE WebSocket (the server tags each event with a
   `lane`); we demux by lane into two columns. The replies persist as
   sibling children of the same user message (shared groupId), so the
   history renderer shows them as columns and "Keep this one" just
   moves the active leaf.

   Designed for N lanes (data model + protocol carry a lane index); the
   UI currently exposes two. Device placement (cuda:N / cpu / cloud)
   rides along per lane for display + persistence and is forward-
   compatible with multi-GPU (the device label can become "cuda:0+1").
   ================================================================ */

(function () {
    'use strict';

    // ---- Model + device helpers -------------------------------------------------

    /** Device label a model is served on, from its backend metadata. Cloud models have none. */
    function llmaGetModelDevice(modelId) {
        const m = (LLMAState.availableModels || []).find(x => x.id === modelId);
        return (m && m.metadata && m.metadata.device) ? m.metadata.device : 'cloud';
    }

    /** Display name for a model id. */
    function llmaModelName(modelId) {
        const m = (LLMAState.availableModels || []).find(x => x.id === modelId);
        return (m && (m.name || m.id)) || modelId || '(model)';
    }

    /** Every place a given model id can run: one option per (backend, device) pair. A single local backend
     *  contributes several (its `devices` metadata: eg "cuda:0,cpu"); multiple backends each add their own.
     *  Each: { backendId, device, provider }. */
    function llmaModelDeviceOptions(modelId) {
        const seen = new Set();
        const out = [];
        for (const m of (LLMAState.availableModels || [])) {
            if (m.id !== modelId) { continue; }
            const backendId = (typeof m.backend_id === 'number') ? m.backend_id : -1;
            // Prefer the multi-device list; fall back to the single device (or cloud).
            const listed = (m.metadata && m.metadata.devices) ? String(m.metadata.devices).split(',') : null;
            const devices = (listed && listed.length) ? listed : [(m.metadata && m.metadata.device) || 'cloud'];
            for (const raw of devices) {
                const device = (raw || '').trim() || 'cloud';
                const key = `${backendId}|${device}`;
                if (seen.has(key)) { continue; }
                seen.add(key);
                out.push({ backendId, device, provider: m.provider || '' });
            }
        }
        return out;
    }

    /** An explicit backend and device stay paired even if a refresh drops one of them.
     *  Older device-only replies keep their original best-effort lookup. */
    function llmaPreferredLaneOption(opts, lane) {
        const pref = LLMAState.laneBackends?.[lane];
        if (!pref || typeof pref !== 'object') { return null; }
        if (!Number.isInteger(pref.backendId) || pref.backendId < 0) { return opts.find(o => o.device === pref.device); }
        return opts.find(o => o.backendId === pref.backendId && (!pref.device || o.device === pref.device))
            || { ...pref, unavailable: true };
    }

    /** Default only an unpinned lane to the first option for this model. */
    function llmaLaneDeviceInfo(lane, modelId) {
        const opts = llmaModelDeviceOptions(modelId);
        let chosen = llmaPreferredLaneOption(opts, lane);
        if (!chosen) { chosen = opts[0] || { backendId: -1, device: llmaGetModelDevice(modelId) || 'cloud' }; }
        return chosen;
    }

    /** Column-header inner markup: model name + a device control. When the model can run on more than one
     *  device/backend the device becomes a <select> (pick where this lane runs for the next send); with a
     *  single device it's a static badge. `device` is the device that this column ran on (or will run on). */
    function llmaLaneHeadHtml(model, device, lane) {
        model = llmaCanonicalModelId(model);
        const name = llmaModelName(model);
        const dev = device || llmaGetModelDevice(model) || 'cloud';
        let full = dev && dev != 'cloud' ? `${name} · ${llmaDeviceLabel(dev)}` : name;
        const nameEl = `<span class="llma-compare-model" title="${llmaEscapeHtml(full)}">${llmaEscapeHtml(name)}</span>`;
        const opts = llmaModelDeviceOptions(model);
        const sel = llmaPreferredLaneOption(opts, lane) || opts.find(o => o.device === dev) || opts[0];
        // A single option (or lane index unknown) → read-only badge; nothing to switch between.
        if ((opts.length < 2 && !sel?.unavailable) || typeof lane !== 'number') {
            return `${nameEl}<span class="llma-compare-device" title="${llmaEscapeHtml(translate('Runs on'))} ${llmaEscapeHtml(dev)}">${llmaEscapeHtml(llmaDeviceLabel(dev))}</span>`;
        }
        // Show even a single alternative, but require a deliberate change before sending.
        const missing = `${llmaDeviceLabel(sel.device)} · ${translate('Backend')} #${sel.backendId} (${translate('unavailable')})`;
        const unavailable = sel.unavailable ? `<option disabled selected value="">${llmaEscapeHtml(missing)}</option>` : '';
        const optHtml = opts.map(o => {
            const val = `${o.backendId}|${o.device}`;
            const isSel = o.backendId === sel.backendId && o.device === sel.device;
            const duplicate = opts.some(other => other.device === o.device && other.backendId !== o.backendId);
            const label = llmaDeviceLabel(o.device) + (duplicate ? ` · ${translate('Backend')} #${o.backendId}` : '');
            return `<option value="${llmaEscapeHtml(val)}"${isSel ? ' selected' : ''}>${llmaEscapeHtml(label)}</option>`;
        }).join('');
        return `${nameEl}` +
            `<select class="llma-compare-device-sel" data-lane="${lane}" data-model="${llmaEscapeHtml(model)}" title="${llmaEscapeHtml(translate('Run this lane on a specific GPU / device (applies to the next message). Put the two lanes on different devices to generate at the same time.'))}">${unavailable}${optHtml}</select>`;
    }

    /** Bind the column-header device selectors once (delegated on the message list). Changing one pins that
     *  lane to the chosen backend for the next send and persists it to session state. */
    function llmaSetupLaneDeviceSelectors() {
        const list = document.getElementById('llma-messages');
        if (!list || list.dataset.llmaLaneDevBound === '1') { return; }
        list.dataset.llmaLaneDevBound = '1';
        list.addEventListener('change', (e) => {
            const sel = e.target.closest && e.target.closest('.llma-compare-device-sel');
            if (!sel) { return; }
            const lane = parseInt(sel.dataset.lane, 10);
            const sep = String(sel.value).indexOf('|');
            if (isNaN(lane) || sep < 0) { return; }
            const backendId = parseInt(sel.value.slice(0, sep), 10);
            const device = sel.value.slice(sep + 1);
            if (isNaN(backendId)) { return; }
            LLMAState.laneBackends = LLMAState.laneBackends || {};
            LLMAState.laneBackends[lane] = { backendId, device };
            llmaSetSessionState({ laneBackends: LLMAState.laneBackends });
            sel.closest('.llma-compare-reselect')?.remove();
            llmaMaybeWarnSameDevice();
        });
    }

    /** If both lanes resolve to the same local device, they can't run at the same time (one device, one
     *  pipeline), so nudge the user to split them across devices. Fires only on an explicit device change. */
    function llmaMaybeWarnSameDevice() {
        const a = llmaLaneDeviceInfo(0, LLMAState.currentModel);
        const b = llmaLaneDeviceInfo(1, LLMAState.compareModelB);
        if (a && b && !a.unavailable && !b.unavailable && a.device === b.device && a.device !== 'cloud' && a.device !== 'auto' && a.backendId === b.backendId) {
            if (typeof llmaShowToast === 'function') {
                llmaShowToast(`${translate('Both lanes are on')} ${llmaDeviceLabel(a.device)}: ${translate("they'll run one after another. Put one on a different device (e.g. cpu) to generate at the same time.")}`, 'info');
            }
        }
    }

    /** Compare mode is "active" (will fan out) only when it's toggled on AND lane B has a model. */
    function llmaIsCompareActive() {
        return LLMAState.compareMode === true && !!LLMAState.compareModelB && !!LLMAState.currentModel;
    }

    /** Restore VS mode from the just-loaded thread so a reload lands exactly where you left off. Compare
     *  state is derived from the thread's own content (per-thread), NOT global session state: if the latest
     *  user turn fanned out to two models, re-enter compare mode with the same lane-A/B models + devices and
     *  the wide layout; otherwise leave compare off. Idempotent; safe to call on every thread load. */
    function llmaRestoreCompareFromThread() {
        const msgs = LLMAState.messages || [];
        let lastUser = null;
        for (let i = msgs.length - 1; i >= 0; i--) { if (msgs[i].role === 'user') { lastUser = msgs[i]; break; } }
        const sibs = (lastUser && typeof llmaCompareSiblings === 'function') ? llmaCompareSiblings(lastUser.id) : [];
        if (sibs.length < 2) {
            // Latest turn wasn't a comparison → make sure compare mode isn't leaking in from another thread.
            if (LLMAState.compareMode) { llmaToggleCompareMode(false, { silent: true }); }
            return;
        }
        const laneA = sibs.find(s => (s.lane ?? 0) === 0) || sibs[0];
        const laneB = sibs.find(s => (s.lane ?? 0) === 1) || sibs[1];
        // Lane A is the active model; lane B seeds the comparison pill.
        if (laneA?.meta?.model) { LLMAState.currentModel = llmaCanonicalModelId(laneA.meta.model); }
        if (laneB?.meta?.model) { LLMAState.compareModelB = llmaCanonicalModelId(laneB.meta.model); }
        // Even a listed local model can be a name-only row. Request both selections together
        // to restore capabilities (including video) and pick up any off-page devices.
        let restoring = [LLMAState.currentModel, LLMAState.compareModelB].some(id => {
            let row = LLMAState.availableModels.find(m => m.id == id);
            // The saved id may be a secondary GGUF shard even when the entire picker fits one page.
            return id && (row ? row.provider == 'hartsy-local' : llmaModelPages.paged || String(id).toLowerCase().endsWith('.gguf'));
        });
        // Keep an explicit backend even while its model page is loading. Older replies only saved the device.
        LLMAState.laneBackends = LLMAState.laneBackends || {};
        for (const [lane, reply] of [laneA, laneB].entries()) {
            const { backendId, device } = reply?.meta || {};
            LLMAState.laneBackends[lane] = { backendId, device };
        }
        // Reflect it in the UI (toggle active, lane-B pill visible, wide layout) without re-persisting.
        llmaToggleCompareMode(true, { silent: true, restoring });
        // Point lane A's pill at the restored model.
        const selA = document.getElementById('llma-model-select');
        if (selA && ([...selA.options].some(o => o.value === LLMAState.currentModel)
            || llmaModelPages.pending(selA, LLMAState.currentModel, restoring))) {
            selA.value = LLMAState.currentModel;
            if (typeof llmaInitModelSelect2 === 'function') llmaInitModelSelect2(selA);
        }
        if (restoring) {
            // Reuse the versioned loader so a newer choice or navigation wins over a late response.
            llmaLoadModels({ restore: true });
        }
    }

    // ---- Top-bar wiring ---------------------------------------------------------

    /** Wire the compare toggle + lane-B model select. Idempotent. Called from llmaSetupTopBar. */
    function llmaSetupCompare() {
        const toggle = document.getElementById('llma-compare-toggle');
        if (toggle && toggle.dataset.llmaBound !== '1') {
            toggle.dataset.llmaBound = '1';
            toggle.addEventListener('click', () => llmaToggleCompareMode(!LLMAState.compareMode));
        }
        const selB = document.getElementById('llma-model-select-b');
        if (selB && selB.dataset.llmaBound !== '1') {
            selB.dataset.llmaBound = '1';
            selB.addEventListener('change', () => {
                LLMAState.compareModelB = selB.value || null;
                llmaModelPages.details(LLMAState.compareModelB);
                llmaSetSessionState({ compareModelB: LLMAState.compareModelB });
                if (typeof llmaUpdateModelChip == 'function') llmaUpdateModelChip();
            });
        }
        // Restore persisted state (init applied session state onto LLMAState before this runs).
        if (LLMAState.compareMode) {
            llmaToggleCompareMode(true, { silent: true });
        }
        llmaSetupLaneDeviceSelectors();
    }

    /** Show/hide lane B + reflect the toggle/body state. Persists to session state. */
    function llmaToggleCompareMode(on, opts = {}) {
        LLMAState.compareMode = !!on;
        const toggle = document.getElementById('llma-compare-toggle');
        const wrap   = document.getElementById('llma-model-select-b-wrap');
        // aria-pressed carries the look too: closing any popover takes `active` off every icon button.
        if (toggle) {
            toggle.setAttribute('aria-pressed', LLMAState.compareMode);
        }
        if (wrap)   wrap.style.display = LLMAState.compareMode ? '' : 'none';
        const container = document.getElementById('llma-container');
        if (container) container.classList.toggle('llma-compare-on', LLMAState.compareMode);
        if (LLMAState.compareMode) {
            llmaPopulateCompareSelect(opts.restoring);
        }
        // The first toggle can choose a second provider without a change event on lane B.
        if (typeof llmaUpdateModelChip == 'function') {
            llmaUpdateModelChip();
        }
        if (!opts.silent) {
            llmaSetSessionState({ compareMode: LLMAState.compareMode });
        }
    }

    /** Fill the lane-B select from the loaded model list, grouped by provider, with the same labels as lane A's. */
    function llmaPopulateCompareSelect(restoring = false) {
        const models = LLMAState.availableModels || [];
        const selB = document.getElementById('llma-model-select-b');
        if (!selB || models.length === 0) return;
        const byProvider = {};
        for (const m of models) {
            const prov = m.provider || 'unknown';
            (byProvider[prov] = byProvider[prov] || []).push(m);
        }
        const provKeys = Object.keys(byProvider);
        const html = provKeys.length === 1
            ? models.map(llmaModelOptionHtml).join('')
            : provKeys.map(p => `<optgroup label="${llmaEscapeHtml(p)}">${byProvider[p].map(llmaModelOptionHtml).join('')}</optgroup>`).join('');
        selB.innerHTML = html;
        // Default lane B to a DIFFERENT model than lane A when possible (comparison is pointless otherwise).
        let target = LLMAState.compareModelB;
        if (!target || (!llmaModelPages.pending(selB, target, restoring) && !models.some(m => m.id == target))) {
            const other = models.find(m => m.id !== LLMAState.currentModel);
            target = (other || models[0]).id;
        }
        selB.value = target;
        LLMAState.compareModelB = selB.value;
        // Upgrade lane B to the same searchable select2 dropdown as lane A (re-init-safe).
        if (typeof llmaInitModelSelect2 === 'function') llmaInitModelSelect2(selB);
    }

    /** Called after the model list (re)loads, so lane B stays populated and current. */
    function llmaCompareOnModelsLoaded() {
        if (!LLMAState.compareMode) return;
        document.querySelectorAll('#llma-messages .llma-compare-reselect').forEach(el => el.remove());
        llmaPopulateCompareSelect();
        // A local page can finish after the history rendered with only the first backend's options.
        const nodes = new Map((LLMAState.allNodes || []).map(node => [node.id, node]));
        for (const col of document.querySelectorAll('#llma-messages .llma-compare-col')) {
            const node = nodes.get(col.dataset.msgId);
            const head = col.querySelector('.llma-compare-head');
            if (head && node?.meta?.model) {
                head.innerHTML = llmaLaneHeadHtml(node.meta.model, node.meta.device, node.lane ?? 0);
            }
        }
    }

    // ---- Sending / streaming ----------------------------------------------------

    /** Stream one prompt to two models over a single multiplexed socket. `payload` is the fully-built
     *  send payload from llmaSendMessage (threadId, message, userMessageId, params, media). */
    function llmaStreamCompare(payload, userMsgId, opts = {}) {
        const laneModels = [LLMAState.currentModel, LLMAState.compareModelB];
        // Resolve each lane's device/backend, honoring any per-lane override from the header dropdown.
        const lanes = [];
        for (const [i, model] of laneModels.entries()) {
            const info = llmaLaneDeviceInfo(i, model);
            if (info.unavailable) {
                const error = `${translate('Backend')} #${info.backendId} · ${llmaDeviceLabel(info.device)} ${translate('is unavailable for this model. Refresh the model list or choose a different backend and device before sending again.')}`;
                if (opts.refused) { opts.refused(error); }
                else { llmaShowToast(error, 'error'); }
                // A saved preference can outlive the thread whose column header offered it.
                const list = document.getElementById('llma-messages');
                if (!list) { return; }
                const choices = list.querySelectorAll(`.llma-compare-device-sel[data-lane="${i}"]`);
                const current = Array.from(choices).reverse().find(el => el.dataset.model === model && el.querySelector('option:disabled:checked'));
                if (current) { current.focus(); }
                else {
                    const head = document.createElement('div');
                    head.className = 'llma-compare-head llma-compare-reselect';
                    head.innerHTML = llmaLaneHeadHtml(model, info.device, i);
                    list.appendChild(head);
                    head.querySelector('select')?.focus();
                }
                return;
            }
            lanes.push({ model, device: info.device, backendId: info.backendId });
        }
        // Per-lane client message ids + state nodes (siblings of the user message, shared groupId).
        lanes.forEach((L, i) => {
            L.lane = i;
            L.msgId = llmaGenerateId();
            L.node = {
                id: L.msgId, role: 'assistant', content: '',
                timestamp: new Date().toISOString(), toolCalls: [],
                parentId: userMsgId, groupId: userMsgId, lane: i,
                meta: { model: L.model, device: L.device, backendId: L.backendId },
            };
            (LLMAState.allNodes = LLMAState.allNodes || []).push(L.node);
        });
        // Lane 0 is the default active leaf (the server agrees) so the thread has a definite path.
        LLMAState.messages.push(lanes[0].node);
        LLMAState.activeLeafId = lanes[0].msgId;

        // Build the columns and grab each lane's bubble.
        const cols = llmaAppendCompareGroupToDOM(userMsgId, lanes);
        cols.forEach((c, i) => { lanes[i].bubble = c.bubble; lanes[i].col = c.col; });

        // Wire the WS payload: models[] replaces the single model field.
        const wsPayload = Object.assign({}, payload);
        delete wsPayload.model;
        wsPayload.models = lanes.map(L => ({ model: L.model, device: L.device, backendId: L.backendId, assistantMessageId: L.msgId }));

        llmaSetStreaming(true);
        llmaA11y.announce(translate('Both models are replying'));
        LLMAState._streamingLanes = lanes;
        const startTime = performance.now();
        let doneCount = 0;

        // One controller per lane handles its own column's incremental render.
        const ctls = lanes.map(L => llmaMakeLaneController(L, startTime));
        for (let i = 0; i < lanes.length; i++) {
            lanes[i].renderer = ctls[i].renderer;
            lanes[i].isDone = ctls[i].isDone;
        }

        let finalized = false;
        const finalizeGroup = () => {
            if (finalized) {
                return;
            }
            finalized = true;
            LLMAState._activeSocket = null;
            LLMAState._streamingLanes = null;
            llmaCompareSettleLeaf(lanes);
            llmaSetStreaming(false);
            // A lane that failed has announced itself; this says the turn is over.
            llmaA11y.announce(lanes.some(L => L.node.unsaved || L.node.meta?.error) ? translate('Comparison finished with errors') : translate('Both replies complete'));
            if (typeof llmaRebuildAssetsForThread === 'function') llmaRebuildAssetsForThread();
            if (typeof llmaSaveActiveThread === 'function') llmaSaveActiveThread();
            if (typeof llmaUpdateContextBar === 'function') llmaUpdateContextBar();
            if (typeof llmaRefreshExactTotalTokens === 'function') llmaRefreshExactTotalTokens();
        };

        const takenUp = llmaActions.turnWatcher(wsPayload.threadId);
        const toolWarning = llmaTurnToolWarnings(wsPayload.threadId);
        let refusalDelivered = false;
        const deliverRefusal = (error, data) => {
            if (!refusalDelivered && data?.refused && opts.refused) {
                refusalDelivered = true;
                opts.refused(error, data.workspaceBlocker);
            }
        };
        try {
            wsPayload.inspectInstructions = true;
            llmaInstructions.last = null;
            llmaInstructions.lastSecond = null;
            LLMAState._activeSocket = makeWSRequest('LLMAssistantSendMessageWS', wsPayload, data => {
                if (data.instructions) {
                    llmaInstructions[data.lane == 1 ? 'lastSecond' : 'last'] = { ...data.instructions, threadId: wsPayload.threadId };
                    return;
                }
                takenUp(data);
                if (toolWarning(data)) return;
                // Every compare event is lane-tagged; route to the right column. Default to lane 0 for safety.
                const lane = (typeof data.lane === 'number' && data.lane >= 0 && data.lane < ctls.length) ? data.lane : 0;
                const ctl = ctls[lane];
                if (!ctl || ctl.isDone()) {
                    return;
                }
                if (data.contextMessageLimit > 0) { lanes[lane].node.meta.messageLimitOmitted = data.contextMessageLimit; return; }
                if (data.contextTrimmed > 0) { lanes[lane].node.meta.windowOmitted = data.contextTrimmed; return; }
                if (data.status) { ctl.status(data); return; }
                if (data.chunk)  { ctl.chunk(data.chunk); }
                if (data.iteration !== undefined) ctl.newIteration();
                if (data.tool_call)   ctl.toolCall(data.tool_call);
                if (data.tool_approval) ctl.toolApproval(data.tool_approval);
                if (data.tool_result) ctl.toolResult(data.tool_result);
                if (data.done) { ctl.done(data); if (++doneCount >= ctls.length) finalizeGroup(); }
            }, 0, (err, data) => {
                if (LLMAState._streamingLanes !== lanes) {
                    deliverRefusal(err, data);
                    return;
                }
                takenUp(data);
                // Core's helper hands every error frame here, one lane's included: that lane fails and the other goes on.
                if (data && typeof data.lane === 'number' && ctls[data.lane]) {
                    if (!ctls[data.lane].isDone()) {
                        ctls[data.lane].fail(err);
                        if (++doneCount >= ctls.length) finalizeGroup();
                    }
                    return;
                }
                // A failure of the socket or of the whole request ends every lane still open. With no frame, the server may still be writing them.
                for (let i = 0; !data && i < ctls.length; i++) {
                    if (!ctls[i].isDone()) {
                        llmaActions.markLost(lanes[i].node);
                    }
                }
                ctls.forEach(c => { if (!c.isDone()) c.fail(err || 'WebSocket error'); });
                finalizeGroup();
                deliverRefusal(err, data);
            });
        } catch (ex) {
            ctls.forEach(c => { if (!c.isDone()) c.fail(ex && ex.message ? ex.message : String(ex)); });
            finalizeGroup();
        }
    }

    /** Builds the incremental-render controller for one lane's column. Mirrors the single-stream render
     *  machinery (throttled markdown, tool bubbles, final asset-swapped render) scoped to one bubble. */
    function llmaMakeLaneController(L, startTime) {
        const bubble = L.bubble;
        let firstChunk = true;
        let done = false;
        // Every chunk of this lane's reply across tool iterations (the renderer's own text restarts at each one).
        let streamedRaw = '';
        const renderer = llmaMakeStreamRenderer(() => bubble);

        return {
            renderer,
            isDone: () => done,
            status(data) {
                if (data.status === 'loading_model') llmaShowLoadStatusInBubble(bubble, `Loading model ${data.model || ''}…`);
                else if (data.status === 'model_ready') llmaShowLoadStatusInBubble(bubble, null);
                else if (data.status === 'queued') llmaShowLoadStatusInBubble(bubble, 'Waiting in queue');
            },
            chunk(text) {
                if (firstChunk) {
                    firstChunk = false;
                    bubble && bubble.querySelector('.llma-typing')?.remove();
                    llmaShowLoadStatusInBubble(bubble, null);
                }
                renderer.appendChunk(text);
                streamedRaw += text;
                L.node.content = renderer.getRawText();
                if (typeof llmaScrollToBottom === 'function') llmaScrollToBottom();
            },
            newIteration() { renderer.breakSegment(); },
            toolCall(tc) {
                renderer.breakSegment();
                L.node.toolCalls = L.node.toolCalls || [];
                L.node.toolCalls.push({ id: tc.id, name: tc.name, arguments: tc.arguments, result: null });
                if (bubble && typeof llmaRenderToolCall === 'function') llmaRenderToolCall(bubble, tc);
            },
            toolApproval(req) {
                if (bubble && typeof llmaRenderToolApproval === 'function') llmaRenderToolApproval(bubble, req);
            },
            toolResult(tr) {
                const entry = (L.node.toolCalls || []).find(t => t.id === tr.id);
                if (entry) entry.result = tr.result;
                if (bubble && typeof llmaRenderToolResult === 'function') llmaRenderToolResult(bubble, tr);
            },
            done(data) {
                if (done) return;
                done = true;
                renderer.cancelPendingRender();
                const elapsed = ((performance.now() - startTime) / 1000).toFixed(1);
                const rawText = renderer.getRawText();
                const fullRaw = data.full_text || rawText;
                const cleanFull = (typeof llmaStripToolTags === 'function') ? llmaStripToolTags(fullRaw) : fullRaw;
                L.node.content = cleanFull;
                L.node.rawContent = fullRaw;
                llmaActions.noteFailure(L.node.parentId, null);
                L.node.meta = Object.assign({}, L.node.meta, { genTime: elapsed, model: L.model, device: L.device });
                if (data.usage) L.node.meta.usage = data.usage;
                if (data.truncated) L.node.meta.truncated = true;
                if (data.reason) L.node.meta.reason = data.reason;
                if (data.stopReason) L.node.meta.stopReason = data.stopReason;
                if (data.failure) L.node.meta.error = data.failure;
                const tc = renderer.ensureTextContainer();
                if (tc) {
                    llmaSetRenderedHtml(tc, (typeof llmaRenderAssistantContent === 'function')
                        ? llmaRenderAssistantContent(llmaStripToolTags(rawText), L.msgId)
                        : llmaRenderMarkdown(rawText));
                    if (typeof llmaPostRenderMermaid === 'function') llmaPostRenderMermaid(tc);
                }
                bubble && bubble.querySelector('.llma-typing')?.remove();
                if (data.failure && typeof llmaAppendErrorToBubble === 'function') llmaAppendErrorToBubble(bubble, data.failure);
                const metaEl = L.col && L.col.querySelector('.llma-msg-meta');
                if (metaEl) {
                    let devLabel = (L.device && L.device != 'cloud') ? `${llmaDeviceLabel(L.device)} · ` : '';
                    metaEl.textContent = [`${devLabel}${elapsed}s${llmaRoundLimitLabel(data) ? ' · ' + llmaRoundLimitLabel(data) : ''}${data.stopReason === 'length' ? ' · ' + translate('cut off (max tokens)') : ''}`, ...llmaHistoryOmissionLabels(L.node.meta)].filter(Boolean).join(' · ');
                    metaEl.classList.toggle('llma-msg-meta-truncated', data.stopReason === 'length');
                }
            },
            fail(err) {
                if (done) return;
                done = true;
                renderer.flushRender();
                bubble && bubble.querySelector('.llma-typing')?.remove();
                llmaShowLoadStatusInBubble(bubble, null);
                const partial = !!streamedRaw || (L.node.toolCalls || []).length > 0;
                if (partial && typeof llmaAppendErrorToBubble === 'function') llmaAppendErrorToBubble(bubble, err);
                else if (typeof llmaShowErrorInBubble === 'function') llmaShowErrorInBubble(bubble, err);
                // A late reply from a previous turn can rebuild both columns. Even a failure before
                // the first token must keep its own error on the local node for that redraw.
                L.node.meta = Object.assign({}, L.node.meta, { error: err });
                if (partial) {
                    L.node.content = (typeof llmaStripToolTags === 'function') ? llmaStripToolTags(streamedRaw) : streamedRaw;
                    L.node.rawContent = streamedRaw;
                }
                else {
                    llmaActions.markUnsaved(L.node);
                    llmaActions.noteFailure(L.node.parentId, err);
                }
                llmaA11y.announceFailure(err);
            },
        };
    }

    /** Persist-on-stop for compare lanes: keep whatever each lane streamed. Returns true if it handled a
     *  compare turn (so the single-stream stop path is skipped). */
    function llmaCompareHandleStop() {
        const lanes = LLMAState._streamingLanes;
        if (!lanes || !lanes.length) return false;
        // A lane that failed with nothing saved has its reason kept for the message both were asked: stopping the other leaves it.
        let failed = lanes.some(L => L.isDone() && L.node.unsaved);
        for (let L of lanes) {
            // A lane that finished or failed keeps what it drew (asset cards and diagrams included).
            if (L.isDone()) {
                continue;
            }
            L.renderer?.flushRender();
            if (L.node && L.bubble) {
                L.bubble.querySelector('.llma-typing')?.remove();
                llmaSettleToolCalls(L.bubble, L.node);
                if (!failed) {
                    llmaActions.noteFailure(L.node.parentId, null);
                }
            }
            // A lane stopped before anything arrived saved no reply.
            if (L.node && !L.node.content && !(L.node.toolCalls || []).length) {
                llmaActions.markUnsaved(L.node);
            }
        }
        llmaCompareSettleLeaf(lanes);
        LLMAState._streamingLanes = null;
        return true;
    }

    /** Puts the page's tip where the server puts it after a comparison: lane 1's reply when it was saved, else the message both were asked. */
    function llmaCompareSettleLeaf(lanes) {
        const first = lanes[0].node;
        LLMAState.activeLeafId = first.unsaved ? first.parentId : first.id;
        LLMAState.messages = llmaComputeActivePath(LLMAState.allNodes, LLMAState.activeLeafId);
    }

    // ---- DOM: live columns ------------------------------------------------------

    /** Appends a compare row (the column shell) to the message list and returns per-lane refs. */
    function llmaAppendCompareGroupToDOM(userMsgId, lanes) {
        const container = document.getElementById('llma-messages');
        if (!container) return [];
        const row = document.createElement('div');
        row.className = 'llma-compare-row';
        row.dataset.groupId = userMsgId;
        const refs = [];
        for (const L of lanes) {
            const col = document.createElement('div');
            col.className = 'llma-compare-col';
            col.dataset.msgId = L.msgId;
            col.dataset.lane = L.lane;
            col.innerHTML =
                `<div class="llma-compare-head">` +
                    llmaLaneHeadHtml(L.model, L.device, L.lane) +
                `</div>` +
                `<div class="llma-msg-body">` +
                    `<div class="llma-msg-bubble ai-bubble"><div class="llma-typing"><span></span><span></span><span></span></div></div>` +
                    `<div class="llma-msg-meta"></div>` +
                `</div>`;
            const body = col.querySelector('.llma-msg-body');
            body.appendChild(llmaBuildCompareActions(L.msgId));
            row.appendChild(col);
            refs.push({ lane: L.lane, col, bubble: col.querySelector('.llma-msg-bubble'), msgId: L.msgId });
        }
        container.appendChild(row);
        if (typeof llmaScrollToBottom === 'function') llmaScrollToBottom();
        return refs;
    }

    /** Per-column action bar: Copy · Copy as Markdown · Use as Prompt · Keep this one · Delete. Reuses the shared
     *  llmaCreateActionBtn helper (same .llma-msg-action-btn element the normal message actions use). */
    function llmaBuildCompareActions(msgId) {
        const actions = llmaActions.emptyBar();
        actions.appendChild(llmaCreateActionBtn(translate('Copy'), () => { if (typeof llmaCopyMessage === 'function') llmaCopyMessage(msgId); }));
        actions.appendChild(llmaCreateActionBtn(translate('Copy as Markdown'), () => llmaActions.copyMarkdown(msgId)));
        actions.appendChild(llmaCreateActionBtn(translate('Use as Prompt'), () => {
            const m = (LLMAState.allNodes || []).find(x => x.id === msgId);
            if (m && typeof llmaSendToPromptBox === 'function') llmaSendToPromptBox(m.content);
        }));
        actions.appendChild(llmaCreateActionBtn(translate('Keep this one'), () => llmaKeepLane(msgId)));
        actions.appendChild(llmaCreateActionBtn(translate('Delete'), () => { if (typeof llmaDeleteMessage === 'function') llmaDeleteMessage(msgId); }));
        for (const button of actions.children) {
            button.type = 'button';
        }
        // Keep this one and Delete change the chat, so they are off while a reply streams.
        for (const button of Array.from(actions.children).slice(-2)) {
            button.dataset.llmaMutates = 'true';
            button.setAttribute('aria-disabled', llmaActions.busy() ? 'true' : 'false');
        }
        return actions;
    }

    /** Converge: make this lane's reply the active path and exit compare mode. The comparison turn stays
     *  visible as columns in history; new messages continue single-model from here. */
    function llmaKeepLane(msgId) {
        if (llmaActions.refuseIfBusy('Stop generation before choosing a reply')) {
            return;
        }
        // A lane that never saved a reply cannot be continued from.
        if (llmaActions.node(msgId)?.unsaved) {
            llmaShowToast('That model saved no reply', 'info');
            return;
        }
        llmaToggleCompareMode(false);
        if (typeof llmaSetActiveLeaf === 'function') {
            llmaSetActiveLeaf(msgId, { focusInput: true });
        }
        const m = (LLMAState.allNodes || []).find(x => x.id === msgId);
        const model = llmaCanonicalModelId(m?.meta?.model);
        if (model) {
            LLMAState.currentModel = model;
            const selA = document.getElementById('llma-model-select');
            if (selA && [...selA.options].some(o => o.value === model)) {
                selA.value = model;
                // Refresh the select2 display to the kept model (native value set alone won't update it).
                if (typeof llmaInitModelSelect2 === 'function') llmaInitModelSelect2(selA);
            }
            llmaSetSessionState({ currentModel: model });
        }
        const keptLabel = model ? llmaModelName(model) : translate('this reply');
        llmaShowToast(`${translate('Kept')} ${keptLabel}, ${translate('continuing single-model.')}`, 'info');
    }

    // ---- DOM: history (thread load / branch switch / converge re-render) ---------

    /** All compare-group siblings (assistant replies sharing a groupId) under a user message, in lane order. */
    function llmaCompareSiblings(userMsgId) {
        const sibs = (LLMAState.allNodes || []).filter(n => n.groupId && n.groupId === userMsgId && n.role === 'assistant');
        return sibs.sort((a, b) => (a.lane ?? 0) - (b.lane ?? 0));
    }

    /** Renders a finished compare group (read-only columns) under an already-rendered user message. */
    function llmaRenderCompareGroupHistory(userMsgId) {
        const sibs = llmaCompareSiblings(userMsgId);
        if (sibs.length < 2) return null;
        const container = document.getElementById('llma-messages');
        if (!container) return null;
        const row = document.createElement('div');
        row.className = 'llma-compare-row';
        row.dataset.groupId = userMsgId;
        for (const node of sibs) {
            const model = (node.meta && node.meta.model) || '';
            const dev = (node.meta && node.meta.device) || '';
            let label = dev && dev != 'cloud' ? `${llmaModelName(model)} · ${llmaDeviceLabel(dev)}` : llmaModelName(model);
            const col = document.createElement('div');
            col.className = 'llma-compare-col';
            col.dataset.msgId = node.id;
            col.dataset.lane = node.lane ?? 0;
            col.innerHTML =
                `<div class="llma-compare-head">` +
                    llmaLaneHeadHtml(model, dev, node.lane ?? 0) +
                `</div>` +
                `<div class="llma-msg-body">` +
                    `<div class="llma-msg-bubble ai-bubble"></div>` +
                    `<div class="llma-msg-meta"></div>` +
                `</div>`;
            const bubble = col.querySelector('.llma-msg-bubble');
            bubble.innerHTML = (typeof llmaRenderAssistantContent === 'function')
                ? llmaRenderAssistantContent(node.content || '', node.id)
                : llmaRenderMarkdown(node.content || '');
            if (typeof llmaPostRenderMermaid === 'function') llmaPostRenderMermaid(bubble);
            // A lane that failed keeps its text, with the error under it, as it showed while streaming.
            if (node.meta && node.meta.error && typeof llmaErrorBlockHtml === 'function') bubble.insertAdjacentHTML('afterend', llmaErrorBlockHtml(node.meta.error));
            if (Array.isArray(node.toolCalls) && node.toolCalls.length && typeof llmaReplayReply == 'function') {
                llmaReplayReply(bubble, node);
            }
            const metaEl = col.querySelector('.llma-msg-meta');
            if (metaEl) {
                const cutOff = node.meta && node.meta.stopReason === 'length';
                metaEl.textContent = [`${label}${node.meta && node.meta.genTime ? ` · ${node.meta.genTime}s` : ''}${cutOff ? ' · ' + translate('cut off (max tokens)') : ''}`, llmaRoundLimitLabel(node.meta), ...llmaHistoryOmissionLabels(node.meta)].filter(Boolean).join(' · ');
                metaEl.classList.toggle('llma-msg-meta-truncated', !!cutOff);
            }
            col.querySelector('.llma-msg-body').appendChild(llmaBuildCompareActions(node.id));
            row.appendChild(col);
        }
        container.appendChild(row);
        return row;
    }

    // --- Public API ---
    window.llmaSetupCompare              = llmaSetupCompare;
    window.llmaToggleCompareMode         = llmaToggleCompareMode;
    window.llmaIsCompareActive           = llmaIsCompareActive;
    window.llmaStreamCompare             = llmaStreamCompare;
    window.llmaCompareHandleStop         = llmaCompareHandleStop;
    window.llmaCompareOnModelsLoaded     = llmaCompareOnModelsLoaded;
    window.llmaCompareSiblings           = llmaCompareSiblings;
    window.llmaRenderCompareGroupHistory = llmaRenderCompareGroupHistory;
    window.llmaRestoreCompareFromThread  = llmaRestoreCompareFromThread;
    window.llmaGetModelDevice            = llmaGetModelDevice;
})();
