/* ================================================================
   LLM Assistant - llmassistant.js
   Main entry point. Wires all modules together.
   Init sequence, top bar, settings modal, assistants, responsive.
   ================================================================ */

'use strict';

// -- Instruction Keys --
const LLMA_INSTRUCTION_KEYS = ['chat', 'vision', 'caption', 'prompt', 'video-prompt', 'randomprompt', 'instructiongen', 'companion'];

// Rotating tips shown on the personalized welcome hero. One is picked at random
// each time llmaRenderPersonalizedWelcome() runs (per the user's "change each time" pref).
// Keep these short, useful, and Swarm/extension-specific.
const LLMA_WELCOME_TIPS = [
    "Tip: I can write to long-term memory — share your name, what you're working on, or any preference and I'll remember it next time.",
    "Tip: Use the <b>generate_image</b> tool in chat to spin up a SwarmUI render without leaving the conversation.",
    "Tip: Drop an image into the input area to ask questions about it (vision-capable assistants only).",
    "Tip: Each assistant has its own personality and tool set — try creating a coding agent, a prompt-crafter, and a research agent and switching between them.",
    "Tip: Press <kbd>Ctrl</kbd>+<kbd>K</kbd> to jump straight to the input box.",
    "Tip: Chats are grouped by date in the sidebar — search by title to find an old conversation fast.",
    "Tip: Click any code block in a reply to copy it. Markdown, mermaid diagrams, and KaTeX math all render inline.",
    "Tip: Adjust temperature, max tokens, and the model per-chat from the assistant panel on the right.",
    "Tip: Tool calls (web search, file read, image gen) show as compact cards in chat — click to expand.",
    "Tip: Your memory profile is strictly per-user — no other Swarm user can read it, ever.",
];

// -- Editing state --
let llmaEditingAsstId = null;
let llmaActiveInstrTab = 'chat';

// -- Model list auto-retry --
// On a fresh restart the LLM backend may still be initializing when the tab opens, so its
// provider hasn't self-registered yet and the model list comes back empty. Rather than make the
// user click refresh, poll until the backend registers and models appear (or we give up).
let llmaModelRetryTimer = null;
let llmaModelRetryCount = 0;
const LLMA_MODEL_RETRY_MAX = 20;         // give up after ~1 minute of polling
const LLMA_MODEL_RETRY_INTERVAL = 3000;  // 3s between attempts

// -- Entry Point --
async function llmaInit() {
    if (!document.getElementById('llma-container')) return;

    // Paint skeleton cards immediately so the gallery isn't blank during the first network round.
    // If the load finishes faster than the user can blink, llmaRenderWelcomeAssistants() will
    // replace the skeleton with real cards before they ever render visibly.
    llmaRenderWelcomeSkeleton();

    const [, ] = await Promise.allSettled([
        llmaLoadVendoredLibs(),
        llmaLoadSettings(),
    ]);

    const [, , , sessionStateResult, ] = await Promise.allSettled([
        llmaLoadAssistants(),
        llmaLoadThreads(),
        llmaLoadTools(),
        llmaGetSessionState(),
        llmaLoadUserProfile(),
        llmaGroups.load(),
    ]);
    const sessionState = sessionStateResult?.status === 'fulfilled' ? (sessionStateResult.value || {}) : {};

    // Apply loaded settings to state
    LLMAState.markdownEnabled = LLMAState.settings?.ui?.markdownEnabled !== false;
    LLMAState.enterToSend     = LLMAState.settings?.ui?.enterToSend     !== false;
    LLMAState.showTokens      = LLMAState.settings?.ui?.showTokens      !== false;
    LLMAState.currentModel    = sessionState.currentModel || LLMAState.settings?.currentModel || null;
    // Restore side-by-side compare selection (lane B model + whether compare was on + per-lane device).
    LLMAState.compareMode     = sessionState.compareMode === true;
    LLMAState.compareModelB   = sessionState.compareModelB || null;
    LLMAState.laneBackends     = (sessionState.laneBackends && typeof sessionState.laneBackends === 'object') ? sessionState.laneBackends : {};
    // A saved pick can be anywhere in the library. Include both lane ids with the first page.
    await llmaLoadModels();

    // Settings and parameter forms come from core's input helpers; build them before anything reads or fills them.
    llmaSettingsForms.build();
    llmaSetupTopBar();
    llmaSetupSidebar();
    llmaSetupInput();
    if (typeof llmaSetupScroll === 'function') llmaSetupScroll();
    if (typeof llmaSetupFindBar === 'function') llmaSetupFindBar();
    if (typeof llmaSetupBulkBar === 'function') llmaSetupBulkBar();
    llmaSetupSettingsPage();
    llmaSetupHooksTab();
    llmaSetupMcpTab();
    llmaSetupSkillsTab();
    llmaSetupSchedulesTab();
    llmaSetupKnowledgeTab();
    llmaSetupReadiness();
    // A saved Code chat must not be shown as Chat while its permission check is still pending.
    await llmaCodeMode.setup();
    llmaSetupAssistantPanel();
    llmaSetupSplitBars();
    llmaSetupKeyboardShortcuts();
    llmaSetupResponsive();
    if (typeof llmaSetupAssets === 'function') llmaSetupAssets();
    llmaContextUI.buildOverlay();
    llmaA11y.setup();
    document.getElementById('llma-settings-btn').disabled = false;
    llmaQuickSettingsReady = true;
    llmaSyncQuickSettings();

    // Restore the last active thread from session state if present and still exists.
    const resumeThreadId = sessionState.activeThreadId;
    const resumeThread   = resumeThreadId && LLMAState.threads.find(t => t.id === resumeThreadId);
    if (resumeThread && (resumeThread.mode != 'code' || llmaCodeMode.canUse)) {
        await llmaSwitchThread(resumeThreadId);
    } else {
        // Fall back: drop straight into an empty chat with the last-used assistant.
        // No thread is persisted until the user actually sends a message.
        const startAsst = LLMAState.assistants.find(a => a.id === LLMAState.activeAssistantId)
                        || LLMAState.assistants[0];
        if (startAsst) {
            llmaStartChatWithAssistant(startAsst.id, { persist: false });
        } else {
            llmaShowWelcome();
        }
    }
    llmaUpdateModelStatus();
    // The first-run guide: the server says whether this user should see it. Not awaited, so the chat is usable meanwhile.
    llmaOnboarding.init();
}

// Start a fresh empty chat session with an assistant without persisting
// a new thread to the backend. The thread is only saved when the user sends
// their first message (see llmaSendMessage → llmaCreateThread).
function llmaStartChatWithAssistant(assistantId, { persist = true, saveCurrent = true, restoreInterrupted = true } = {}) {
    if (LLMAState.sendPreparing) {
        llmaShowToast(translate('Wait for the current message to finish preparing before switching chats.'), 'info');
        return;
    }
    const assistant = LLMAState.assistants.find(a => a.id === assistantId);
    if (!assistant) return;
    const hadActiveThread = !!LLMAState.activeThreadId;

    if (saveCurrent && LLMAState.isGenerating) {
        llmaShowToast(translate('Stop generation before switching chats'), 'info');
        return;
    }
    if (saveCurrent && typeof llmaAttachmentReading === 'function' && llmaAttachmentReading()) {
        llmaShowToast(translate('Wait for the attachment to finish loading.'), 'info');
        return;
    }
    if (saveCurrent && !LLMAState.activeThreadId && (LLMAState.attachedImage || llmaChatDocuments.hasPending())) {
        llmaShowToast(translate('Send or remove the attachment before switching chats.'), 'info');
        return;
    }
    // A mode switch has already saved the outgoing draft before changing its view.
    if (saveCurrent && LLMAState.activeThreadId) {
        if (!llmaCodeMode.saveDraft()) return;
        let input = document.getElementById('llma-input');
        if (input) {
            input.value = '';
            input.dispatchEvent(new Event('input', { bubbles: true }));
        }
    }

    llmaInvalidateThreadNavigation();
    LLMAState.activeAssistantId = assistantId;
    LLMAState.activeThreadId    = null;
    llmaSessions.onThreadLoaded(null);
    LLMAState.draftParams       = null;
    llmaCodeMode.onNewChat();
    LLMAState.activeThreadAssistantId = null;
    LLMAState.activeThreadToolsEnabled = null;
    llmaSetApprovalMode('ask', false);
    LLMAState.activeThreadAutoEnhance = null;
    llmaRewriteControls.onNewChat();
    if (typeof llmaCloseLingeringSocket === 'function') llmaCloseLingeringSocket();
    LLMAState.activeThreadMemoryExtraction = null;
    if (typeof llmaUpdateMemoryToggleBtn === 'function') llmaUpdateMemoryToggleBtn();
    LLMAState.messages          = [];
    LLMAState.assets            = [];
    // Files waiting in the chat just left stay with it.
    llmaChatDocuments.renderPending();
    if (typeof llmaUpdateToolsToggleBtn === 'function') llmaUpdateToolsToggleBtn();

    // Clear rendered messages so the empty-chat CSS state kicks in
    const msgList = document.getElementById('llma-messages');
    if (msgList) msgList.innerHTML = '';

    const titleEl = document.getElementById('llma-thread-title');
    if (titleEl) titleEl.textContent = `${translate('Chat with')} ${assistant.name}`;

    llmaShowChatPanel();
    llmaUpdateContextBar();
    llmaRenderThreadList(LLMAState.threads);
    llmaRenderAssistantPanel(assistantId);
    llmaRenderEmptyChatGreeting();
    llmaRewriteControls.refresh();
    if (saveCurrent && hadActiveThread) llmaCodeMode.restoreDraft();
    if (restoreInterrupted && typeof llmaRestoreInterruptedDraft === 'function') llmaRestoreInterruptedDraft();

    if (persist) {
        llmaRequest('LLMAssistantSetActiveAssistant', { assistantId }).catch(() => {});
    }

    setTimeout(() => document.getElementById('llma-input')?.focus(), LLMA_CONSTANTS.INPUT_FOCUS_DELAY_MS);
}

// -- Settings --
async function llmaLoadSettings() {
    try {
        const result = await llmaRequest('LLMAssistantGetSettings', {});
        LLMAState.settings = result?.settings
            ? llmaMergeSettings(LLMA_DEFAULT_SETTINGS, typeof result.settings === 'string' ? JSON.parse(result.settings) : result.settings)
            : { ...LLMA_DEFAULT_SETTINGS };
    } catch {
        LLMAState.settings = { ...LLMA_DEFAULT_SETTINGS };
    }
    // The top bar's "don't remember this chat" button shows only while the automatic extractor is on.
    if (typeof llmaUpdateMemoryToggleBtn === 'function') llmaUpdateMemoryToggleBtn();
    // The pause switches and the admin switch are the server's to say (they are not saved with the other settings).
    if (typeof llmaRefreshMemoryControls === 'function') llmaRefreshMemoryControls();
}

/** Persist just the user's changes. Never promote a merged server default into a personal override. */
async function llmaSaveSettings(patch, failure = 'Failed to save settings', alreadyApplied = false) {
    if (!Object.keys(patch).length) return true;
    let saved = await llmaUserAction(async () => {
        let reply = await llmaRequest('LLMAssistantSaveSettings', { settings: JSON.stringify(patch) });
        if (!reply?.success) throw new Error(reply?.error || translate('Save failed'));
        return reply;
    }, translate(failure));
    if (!saved) return false;
    // The overlay applies gestures immediately. An older acknowledgement must not roll one back.
    if (alreadyApplied) return true;
    LLMAState.settings = llmaMergeSettings(LLMAState.settings || {}, patch);
    return true;
}

/** Compare the form's values with its opening state, including nested Companion buttons and chatter. */
function llmaSettingsChanges(before, after) {
    let patch = {};
    for (let [key, value] of Object.entries(after)) {
        if (value && typeof value == 'object' && !Array.isArray(value)) {
            let changes = llmaSettingsChanges(before?.[key], value);
            if (Object.keys(changes).length) patch[key] = changes;
        }
        else if (before?.[key] !== value) {
            patch[key] = value;
        }
    }
    return patch;
}

// -- Assistants --
async function llmaLoadAssistants() {
    try {
        const result = await llmaRequest('LLMAssistantGetAssistants', {});
        LLMAState.assistants = Array.isArray(result?.assistants) ? result.assistants : [];
        LLMAState.activeAssistantId = result?.activeAssistantId || LLMAState.activeAssistantId || 'default';
        LLMAState.canWriteShared = !!result?.canWriteShared;
        LLMAState.loadErrors.assistants = null;
    } catch (e) {
        LLMAState.assistants = [];
        LLMAState.loadErrors.assistants = llmaShortError(e) || translate('Failed to load assistants');
    }
    // An edit to this assistant or its parent can change what the open chat offers.
    llmaUpdateToolsToggleBtn();
    llmaUpdateToolApprovalAvailability();
}

// -- Model Loading --
// opts.noRetry: skip auto-scheduling a readiness poll on an empty/failed result (used by the
// retry tick itself, which manages its own loop).
async function llmaLoadModels(opts = {}) {
    try {
        let result = await llmaModelPages.load(opts);
        if (!result) {
            return;
        }
        const models = Array.isArray(result?.models) ? result.models : [];
        LLMAState.availableModels = models;
        LLMAState.loadErrors.models = null;
        LLMAState.noBackendsRunning = models.length == 0 && !result.scanning;
        // Some backends may have timed out / errored while others returned models — surface a
        // non-blocking notice rather than silently dropping them from the list.
        const modelWarnings = Array.isArray(result?.warnings) ? result.warnings : [];
        LLMAState.loadErrors.modelWarnings = modelWarnings;
        if (modelWarnings.length > 0 && typeof llmaShowToast === 'function') {
            llmaShowToast(`${translate('Model discovery warning')} ${modelWarnings.join('; ')}`, 'warning');
        }

        const sel = document.getElementById('llma-model-select');
        if (sel) {
            if (models.length > 0) {
                // Group models by provider for clearer display
                const byProvider = {};
                for (const m of models) {
                    const prov = m.provider || 'unknown';
                    if (!byProvider[prov]) byProvider[prov] = [];
                    byProvider[prov].push(m);
                }
                const providerKeys = Object.keys(byProvider);
                if (providerKeys.length === 1) {
                    sel.innerHTML = models.map(llmaModelOptionHtml).join('');
                } else {
                    sel.innerHTML = providerKeys.map(prov =>
                        `<optgroup label="${llmaEscapeHtml(prov)}">` +
                        byProvider[prov].map(llmaModelOptionHtml).join('') +
                        `</optgroup>`
                    ).join('');
                }
            } else {
                sel.innerHTML = `<option value="" disabled>${result.scanning ? translate('Scanning local models…') : translate('No models found')}</option>`;
            }
        }

        if (models.length > 0) {
            llmaSetModelSelectError(false);
            llmaApplyModelSelection();
            // Backend registered and gave us models — stop any in-flight readiness polling.
            llmaStopModelRetry();
            // The first-run guide may still be saying that there is no backend.
            llmaOnboarding.onModels();
        } else {
            llmaSetModelSelectError(true);
            // Empty list usually means the backend is still loading — keep polling until it shows up.
            if (!opts.noRetry && !result.scanning) {
                llmaScheduleModelRetry();
            }
        }
    } catch (e) {
        llmaSetModelSelectError(true);
        LLMAState.loadErrors.models = llmaShortError(e) || translate('Failed to load models');
        LLMAState.noBackendsRunning = false;
        if (!opts.noRetry) llmaScheduleModelRetry();
    }
    llmaUpdateModelStatus();
}

// Apply the remembered model to the dropdown. Prefers the resolved per-user choice
// (LLMAState.currentModel, set from session state) over the global settings fallback, so the
// user's selection wins regardless of the parallel load order at startup. Falls back to the first
// model only when nothing is remembered or the saved one is gone (eg the GGUF was deleted).
// True when SwarmUI's bundled jQuery + select2 are available (they're loaded globally by core).
function llmaModelSelect2Ready() {
    return typeof window.$ === 'function' && window.$.fn && typeof window.$.fn.select2 === 'function';
}

// Upgrade a native model <select> to SwarmUI's searchable select2 dropdown (the same component the
// Generate tab uses, theme "bootstrap-5"). Re-init-safe: destroys any prior instance first, so a
// model-list refresh that replaces the <option>s is always reflected. select2 raises its selection
// on the jQuery layer, which does NOT trigger addEventListener('change') handlers — so we bridge it
// to a native change event, keeping the existing "save model" handlers firing exactly once.
// No-ops (leaving the plain native select) if select2 isn't present.
function llmaInitModelSelect2(sel) {
    if (!sel || !llmaModelSelect2Ready()) return;
    const $sel = window.$(sel);
    if ($sel.data('select2')) {
        try { $sel.select2('destroy'); } catch (_) { /* not initialized */ }
    }
    // dropdownCssClass tags the body-appended panel so our theme CSS can reach it (the panel lives
    // outside .llma-topbar, so scoped selectors miss it — this is why the list looked unstyled).
    let options = { theme: 'bootstrap-5', width: '240px', dropdownCssClass: 'llma-select2-dropdown' };
    if (llmaModelPages.paged) {
        options.ajax = llmaModelPages.searchOptions(sel);
    }
    $sel.select2(options);
    $sel.off('select2:select.llma').on('select2:select.llma', e => {
        llmaModelPages.remember(e.params?.data?.records);
        sel.dispatchEvent(new Event('change', { bubbles: true }));
    });
}

function llmaApplyModelSelection() {
    const sel = document.getElementById('llma-model-select');
    const models = LLMAState.availableModels || [];
    if (!sel || models.length === 0) return;
    const saved = LLMAState.currentModel || LLMAState.settings?.currentModel;
    if (saved && (llmaModelPages.pending(sel, saved) || models.some(m => m.id == saved))) {
        sel.value = saved;
        LLMAState.currentModel = saved;
    }
    else {
        // Nothing (valid) remembered: the dropdown already shows its first option natively, so adopt
        // whatever it shows instead of leaving state null (which made Send silently refuse).
        if (!sel.value || !models.some(m => m.id === sel.value)) {
            sel.selectedIndex = 0;
        }
        LLMAState.currentModel = sel.value;
    }
    // Enhance to the searchable dropdown (after the value is set so it shows the right selection).
    llmaInitModelSelect2(sel);
    llmaUpdateModelStatus();
    // Keep the compare lane-B picker in sync with the freshly-loaded model list.
    if (typeof llmaCompareOnModelsLoaded === 'function') llmaCompareOnModelsLoaded();
}

// Schedule a single delayed re-fetch of the model list. Each empty load reschedules the next, so
// the list fills in automatically once the backend finishes loading — no manual refresh needed.
function llmaScheduleModelRetry() {
    if (llmaModelRetryTimer) return;                          // already polling
    if (llmaModelRetryCount >= LLMA_MODEL_RETRY_MAX) return;  // gave up
    llmaModelRetryTimer = setTimeout(async () => {
        llmaModelRetryTimer = null;
        llmaModelRetryCount++;
        await llmaLoadModels();  // reschedules itself if still empty, stops once models appear
    }, LLMA_MODEL_RETRY_INTERVAL);
}

function llmaStopModelRetry() {
    if (llmaModelRetryTimer) {
        clearTimeout(llmaModelRetryTimer);
        llmaModelRetryTimer = null;
    }
    llmaModelRetryCount = 0;
}

// -- Top Bar --
function llmaSetupTopBar() {
    llmaSetupModelSelect();
    if (typeof llmaSetupCompare === 'function') llmaSetupCompare();
    llmaSetupModelMenu();
    llmaSetupParamsPopover();
    llmaSetupExportMenu();
    llmaRewriteControls.setup();

    const settingsBtn = document.getElementById('llma-settings-btn');
    if (settingsBtn) settingsBtn.addEventListener('click', llmaOpenSettings);

    const asstToggle = document.getElementById('llma-asst-toggle');
    if (asstToggle) {
        asstToggle.addEventListener('click', () => {
            if (window.innerWidth > 1050) {
                // Wide layout: the panel is a collapsible column, not a drawer.
                document.getElementById('llma-split-right-btn')?.click();
                return;
            }
            const panel = document.getElementById('llma-asst-panel');
            if (!panel) return;
            panel.classList.toggle('panel-open');
            asstToggle.classList.toggle('active', panel.classList.contains('panel-open'));
        });
    }
}

// -- Model picker placement --
/** The top bar width below which its model selects give way to the composer's model chip. */
let LLMA_MODEL_COMPACT_BELOW = 900;

/**
 * Puts the one model picker where it can be used: the selects in the top bar while it is wide enough, else beside the model chip, which
 * opens them as a popover. The chip stands by the message box, and in the top bar while no chat shows (the assistant gallery has no
 * message box).
 */
function llmaPlaceModelPicker() {
    let container = document.getElementById('llma-container');
    let topAnchor = document.getElementById('llma-model-anchor');
    let chipAnchor = document.getElementById('llma-chip-anchor');
    let wrap = document.getElementById('llma-model-select-wrap');
    let send = document.getElementById('llma-send-btn');
    let chat = document.getElementById('llma-chat-panel');
    if (!container || !topAnchor || !chipAnchor || !wrap || !send || !chat) {
        return;
    }
    let compact = container.classList.contains('llma-model-compact');
    let home = compact ? chipAnchor : topAnchor;
    if (wrap.parentElement != home) {
        llmaCloseModelMenu();
        home.appendChild(wrap);
    }
    let inTopBar = compact && chat.style.display == 'none';
    if (inTopBar != (chipAnchor.parentElement == topAnchor)) {
        llmaCloseModelMenu();
        if (inTopBar) {
            topAnchor.appendChild(chipAnchor);
        }
        else {
            send.parentElement.insertBefore(chipAnchor, send);
        }
    }
}

/** Shows one model picker for the width there is (llmaPlaceModelPicker), and wires the chip that opens it where the top bar is narrow. */
function llmaSetupModelMenu() {
    let container = document.getElementById('llma-container');
    let topbar = document.querySelector('.llma-topbar');
    let chipAnchor = document.getElementById('llma-chip-anchor');
    let chip = document.getElementById('llma-model-chip');
    if (!container || !topbar || !chipAnchor || !chip) {
        return;
    }
    // A ResizeObserver on the bar catches width changes from the sidebar and panel too, not just the window's.
    if (typeof ResizeObserver != 'undefined') {
        let applyCompact = () => {
            // A tab that is not showing has no width: it keeps what it had.
            if (topbar.clientWidth == 0) {
                return;
            }
            let compact = topbar.clientWidth < LLMA_MODEL_COMPACT_BELOW;
            container.classList.toggle('llma-model-compact', compact);
            topbar.classList.toggle('llma-bar-compact', compact);
            llmaPlaceModelPicker();
        };
        new ResizeObserver(applyCompact).observe(topbar);
        applyCompact();
    }
    chip.addEventListener('click', e => {
        e.stopPropagation();
        let open = !chipAnchor.classList.contains('llma-model-open');
        llmaCloseAllPopovers();
        chipAnchor.classList.toggle('llma-model-open', open);
    });
    // Close after picking a model (native change bubbles up from either lane's select).
    chipAnchor.addEventListener('change', () => llmaCloseModelMenu());
    // Outside-click closes it (the select2 dropdown lives on <body>, so ignore clicks inside it).
    document.addEventListener('click', e => {
        if (!chipAnchor.contains(e.target) && !e.target.closest('.select2-container, .select2-dropdown')) {
            llmaCloseModelMenu();
        }
    });
}

/** Closes the model chip's popover. */
function llmaCloseModelMenu() {
    document.getElementById('llma-chip-anchor')?.classList.remove('llma-model-open');
}

function llmaSetupModelSelect() {
    const sel = document.getElementById('llma-model-select');
    if (!sel) return;
    sel.addEventListener('change', async () => {
        const model = sel.value;
        if (!model || sel.disabled) return;
        // A send while the save is in flight must use the model shown in the picker.
        LLMAState.currentModel = model;
        llmaModelPages.details(model);
        llmaUpdateModelStatus();
        sel.disabled = true;
        try {
            // A refused preference write must never redirect a pending message to a different provider.
            let saved = await llmaSaveSettings({ currentModel: model }, 'Model selected for this page only. Could not save the preference');
            if (saved && LLMAState.currentModel == model && sel.value == model) {
                llmaSetSessionState({ currentModel: model });
            }
        }
        finally {
            sel.disabled = false;
        }
    });
    // Refresh the local catalog directly. A global refresh would scan every image model and block on metadata.
    const refreshBtn = document.getElementById('llma-model-refresh');
    if (refreshBtn) {
        refreshBtn.addEventListener('click', async () => {
            if (refreshBtn.dataset.llmaBusy === '1') return;
            refreshBtn.dataset.llmaBusy = '1';
            refreshBtn.classList.add('spinning');
            try {
                llmaStopModelRetry();
                await llmaLoadModels({ refresh: true });
                if (LLMAState.loadErrors.models) {
                    llmaShowToast(LLMAState.loadErrors.models, 'error');
                }
                else {
                    llmaShowToast(llmaModelPages.scanning ? 'Scanning local models…' : 'Model list refreshed.', 'info');
                }
            } catch (e) {
                llmaShowToast(llmaShortError(e) || 'Refresh failed', 'error');
            } finally {
                refreshBtn.classList.remove('spinning');
                refreshBtn.dataset.llmaBusy = '0';
            }
        });
    }

    // Unload button — frees the resident LLM model's VRAM/RAM so an image model can load. The model
    // lazily reloads on the next chat message, so this is safe to click any time.
    const unloadBtn = document.getElementById('llma-model-unload');
    if (unloadBtn) {
        unloadBtn.addEventListener('click', async () => {
            if (unloadBtn.dataset.llmaBusy === '1') return;
            unloadBtn.dataset.llmaBusy = '1';
            unloadBtn.classList.add('spinning');
            try {
                const res = await llmaRequest('LLMAssistantUnloadModels', {});
                const freed = res?.freed || 0;
                llmaShowToast(freed > 0 ? translate('LLM model unloaded — VRAM freed.') : translate('No LLM model was loaded.'), 'info');
            } catch (e) {
                llmaShowToast(llmaShortError(e) || 'Unload failed', 'error');
            } finally {
                unloadBtn.classList.remove('spinning');
                unloadBtn.dataset.llmaBusy = '0';
            }
        });
    }
}

// Reflects "something's wrong with model selection" as a red outline on the dropdown (no model
// available / none selected). Healthy state shows no indicator — matches SwarmUI's quiet styling.
function llmaSetModelSelectError(hasError) {
    document.getElementById('llma-model-select')?.classList.toggle('error', !!hasError);
}

/**
 * Briefly pulses and focuses the model picker to point the user at it (eg they tried to send with no model selected). The toast says
 * what's wrong; this says where to fix it.
 */
function llmaFlashModelSelect() {
    let sel = document.getElementById('llma-model-select');
    if (!sel) {
        return;
    }
    sel.classList.add('error');
    // The searchable dropdown stands in front of the select: it is what shows, and what takes the keyboard. Where the top bar is narrow
    // both are inside the chip's closed list, and the chip is what shows.
    let shown = sel.nextElementSibling?.classList.contains('select2-container') ? sel.nextElementSibling : null;
    let chip = document.getElementById('llma-model-chip');
    (chip?.offsetParent ? chip : shown?.querySelector('.select2-selection') || sel).focus({ preventScroll: false });
    for (let part of [sel, shown, chip]) {
        if (part) {
            part.classList.add('llma-flash');
            setTimeout(() => part.classList.remove('llma-flash'), 1100);
        }
    }
}

function llmaUpdateModelStatus() {
    if (llmaThinking.menu) llmaThinking.refresh();
    llmaSetModelSelectError(!LLMAState.currentModel);
    llmaUpdateAttachAvailability();
    llmaUpdateModelChip();
    if (typeof llmaUpdateToolApprovalAvailability === 'function') llmaUpdateToolApprovalAvailability();
}

/** Composer model chip (narrow screens): shows which model will answer; llmaSetupModelMenu opens the picker from it. */
function llmaUpdateModelChip() {
    llmaUpdateModelDestination();
    const chip = document.getElementById('llma-model-chip');
    if (!chip) {
        return;
    }
    const model = LLMAState.currentModel;
    const text = document.getElementById('llma-model-chip-text');
    if (text) {
        const short = (m) => m.split(/[\\/]/).pop().replace(/\.gguf$/i, '');
        const versus = LLMAState.compareMode === true && LLMAState.compareModelB && model;
        text.textContent = versus ? `${short(model)} vs ${short(LLMAState.compareModelB)}` : (model ? short(model) : translate('Select a model'));
    }
    // The accessible name keeps the words the chip shows, so it can be asked for by what is on screen.
    chip.setAttribute('aria-label', `${text?.textContent || ''}: ${translate('Switch model')}`);
    chip.classList.toggle('warn', !model);
    chip.title = model ? `${model}\n${translate('Click to switch model')}` : translate('No model selected: click to pick one');
}

// Sets what the paperclip / attach button offers for the active model. Documents are always offered (their text goes to any model). Images are offered unless the model is
// known to take none — see llmaIsVisionModel for the fail-open semantics. Video is strict (llmaIsVideoModel): only when the model says it takes video.
function llmaUpdateAttachAvailability() {
    llmaSnapshot.refresh();
    const label = document.getElementById('llma-attach-label');
    if (!label) return;
    const model = (LLMAState.availableModels || []).find(m => m.id === LLMAState.currentModel);
    const cap = llmaIsVisionModel(model);
    const video = llmaIsVideoModel(model);
    const fileInput = document.getElementById('llma-attach-file');
    const offered = [];
    if (cap !== false) offered.push('image/*');
    if (video) offered.push(LLMA_VIDEO_ACCEPT);
    offered.push(llmaChatDocuments.accept());
    if (fileInput) fileInput.accept = offered.join(',');
    if (video) {
        label.title = translate(cap === false ? 'Attach video or document' : 'Attach image, video or document');
    } else {
        label.title = translate(cap === false ? 'Attach a document (this model takes no images)' : 'Attach image or document');
    }
}

// -- Params Popover --
let llmaQuickSettingsReady = false;

/** A chat switch must never let the previous chat's open form apply values to the new one. */
function llmaSyncQuickSettings() {
    let button = document.getElementById('llma-params-btn');
    if (!button) return;
    button.disabled = !llmaQuickSettingsReady || llmaThreadLoading;
    if (button.disabled) {
        document.getElementById('llma-params-popover').style.display = 'none';
        button.classList.remove('active');
    }
}

function llmaSetupParamsPopover() {
    const btn     = document.getElementById('llma-params-btn');
    const popover = document.getElementById('llma-params-popover');
    const apply   = document.getElementById('llma-params-apply');
    const reset   = document.getElementById('llma-params-reset');
    if (!btn || !popover) return;

    let cleanup = null;
    let changed = new Set();
    for (let key of ['temperature', 'max-tokens', 'top-p', 'context', 'loops']) {
        document.getElementById('llma-p-' + key)?.addEventListener('input', () => changed.add(key));
    }
    document.getElementById('llma-open-defaults')?.addEventListener('click', () => {
        llmaOpenSettings();
        document.querySelector('.llma-modal-tab[data-tab="general"]').click();
    });
    btn.addEventListener('click', (e) => {
        e.stopPropagation();
        llmaCloseAllPopovers(popover);
        const open = popover.style.display === 'none';
        popover.style.display = open ? '' : 'none';
        btn.classList.toggle('active', open);

        if (open) {
            const tp = (LLMAState.activeThreadId ? LLMAState.threadParams[LLMAState.activeThreadId] : LLMAState.draftParams) || {};
            const d  = LLMAState.settings?.parameters || {};
            const assistantId = LLMAState.activeThreadAssistantId || LLMAState.activeAssistantId;
            const assistant = LLMAState.assistants.find(a => a.id === assistantId);
            const get = (k) => tp[k] ?? d[k];
            const effective = key => tp[key] ?? assistant?._effectiveParameters?.[key] ?? d[key];
            llmaSetEl('llma-p-temperature',     effective('temperature') ?? LLMA_DEFAULT_SETTINGS.parameters.temperature);
            llmaSetEl('llma-p-max-tokens',      effective('maxTokens')   ?? 4096);
            llmaSetEl('llma-p-top-p',           effective('topP')        ?? 0.9);
            llmaSetEl('llma-p-context',         get('maxContextMessages') ?? 0);
            llmaSetEl('llma-p-loops',           get('loops')              ?? 0);
            changed.clear();
        }

        if (open) {
            cleanup = llmaPopoverClickAway(popover, btn, () => {
                popover.style.display = 'none';
                btn.classList.remove('active');
            });
        } else if (cleanup) { cleanup(); }
    });

    if (apply) {
        apply.addEventListener('click', () => {
            let previous = LLMAState.activeThreadId ? LLMAState.threadParams[LLMAState.activeThreadId] : LLMAState.draftParams;
            let params = { ...previous };
            // Preserve the assistant's values for every untouched field, including the advanced controls.
            if (changed.has('temperature')) params.temperature = llmaReadBoundedNumber('llma-p-temperature');
            if (changed.has('max-tokens')) params.maxTokens = llmaReadBoundedInt('llma-p-max-tokens') || undefined;
            if (changed.has('top-p')) params.topP = llmaReadBoundedNumber('llma-p-top-p');
            if (changed.has('context')) params.maxContextMessages = llmaReadBoundedInt('llma-p-context') || undefined;
            if (changed.has('loops')) params.loops = llmaReadBoundedInt('llma-p-loops') || undefined;
            if (LLMAState.activeThreadId) {
                LLMAState.threadParams[LLMAState.activeThreadId] = params;
            } else {
                LLMAState.draftParams = params;
            }
            llmaShowToast('Parameters applied to this chat', 'success');
            popover.style.display = 'none';
            btn.classList.remove('active');
        });
    }

    if (reset) {
        reset.addEventListener('click', () => {
            if (LLMAState.activeThreadId) delete LLMAState.threadParams[LLMAState.activeThreadId];
            else LLMAState.draftParams = null;
            llmaShowToast('Chat parameters reset', 'info');
            popover.style.display = 'none';
            btn.classList.remove('active');
        });
    }
}

// -- Export Menu --
function llmaSetupExportMenu() {
    const btn  = document.getElementById('llma-export-btn');
    const menu = document.getElementById('llma-export-menu');
    if (!btn || !menu) return;

    let cleanup = null;
    btn.addEventListener('click', (e) => {
        e.stopPropagation();
        llmaCloseAllPopovers(menu);
        const open = menu.style.display === 'none';
        menu.style.display = open ? '' : 'none';
        btn.classList.toggle('active', open);
        if (open) {
            cleanup = llmaPopoverClickAway(menu, btn, () => {
                menu.style.display = 'none';
                btn.classList.remove('active');
            });
        } else if (cleanup) { cleanup(); }
    });

    document.getElementById('llma-export-json')?.addEventListener('click', () => { llmaExportThread('json'); menu.style.display = 'none'; });
    document.getElementById('llma-export-md')?.addEventListener('click',   () => { llmaExportThread('md');   menu.style.display = 'none'; });
    document.getElementById('llma-export-txt')?.addEventListener('click',  () => { llmaExportThread('txt');  menu.style.display = 'none'; });
}

// -- Sidebar --
function llmaSetupSidebar() {
    const toggle = document.getElementById('llma-sidebar-toggle');
    if (toggle) {
        toggle.addEventListener('click', () => {
            const cont = document.getElementById('llma-container');
            if (!cont) return;
            const mobile = window.innerWidth <= 680;
            if (mobile) {
                document.getElementById('llma-sidebar')?.classList.toggle('sidebar-open');
            } else {
                const isCollapsed = cont.classList.contains('sidebar-collapsed');
                cont.classList.toggle('sidebar-collapsed', !isCollapsed);
                localStorage.setItem('llma_sidebar_collapsed', !isCollapsed ? 'true' : 'false');
                const leftBtn = document.getElementById('llma-split-left-btn');
                if (leftBtn) {
                    leftBtn.innerHTML = !isCollapsed ? '&#x21DB;' : '&#x21DA;';
                }
            }
        });
    }

    // The search box (titles at once, messages after a pause), the import button and its preview dialog.
    llmaLibrary.setup();

    const newBtn = document.getElementById('llma-new-thread-btn');
    if (newBtn) {
        newBtn.addEventListener('click', () => {
            // Start a fresh empty chat with the current assistant (no thread
            // is saved until the first message is sent). If there is no
            // current assistant, fall back to the welcome gallery.
            if (LLMAState.activeAssistantId
                && LLMAState.assistants.some(a => a.id === LLMAState.activeAssistantId)) {
                llmaStartChatWithAssistant(LLMAState.activeAssistantId, { persist: false });
            } else {
                llmaShowWelcome();
            }
            if (window.innerWidth <= 680) {
                document.getElementById('llma-sidebar')?.classList.remove('sidebar-open');
            }
        });
    }
}

// -- Assistant Panel --
function llmaSetupAssistantPanel() {
    const collapse = document.getElementById('llma-panel-collapse');
    if (collapse) {
        collapse.addEventListener('click', () => {
            const cont = document.getElementById('llma-container');
            if (!cont) return;
            const tablet = window.innerWidth <= 1050;
            if (tablet) {
                const panel = document.getElementById('llma-asst-panel');
                panel?.classList.remove('panel-open');
                document.getElementById('llma-asst-toggle')?.classList.remove('active');
            } else {
                // Use the same container-level toggle as the split bar quickbutton
                const isCollapsed = cont.classList.contains('panel-collapsed');
                cont.classList.toggle('panel-collapsed', !isCollapsed);
                localStorage.setItem(llmaCodeMode.isCode ? 'llma_code_collapsed' : 'llma_panel_collapsed', !isCollapsed ? 'true' : 'false');
                const rightBtn = document.getElementById('llma-split-right-btn');
                if (rightBtn) {
                    rightBtn.innerHTML = !isCollapsed ? '&#x21DA;' : '&#x21DB;';
                }
            }
        });
    }
}

// -- Resizable split bars (like the Generate page) --
function llmaSetupSplitBars() {
    const container = document.getElementById('llma-container');
    if (!container) return;

    for (let [key, prop, max] of [['sidebar', 'sidebar', LLMA_CONSTANTS.MAX_SIDEBAR_PX], ['panel', 'chat', LLMA_CONSTANTS.MAX_PANEL_PX], ['code', 'code', 1600]]) {
        let size = parseInt(localStorage.getItem('llma_' + key + '_w'), 10);
        if (size >= 180) {
            container.style.setProperty('--llma-' + prop + '-w', Math.min(max, size) + 'px');
        }
    }

    const leftBar  = document.getElementById('llma-split-left');
    const rightBar = document.getElementById('llma-split-right');

    // Layout clamp ranges pulled from LLMA_CONSTANTS so the rest of the UI agrees on bounds.
    const MIN_SIDEBAR = LLMA_CONSTANTS.MIN_SIDEBAR_PX;
    const MAX_SIDEBAR = LLMA_CONSTANTS.MAX_SIDEBAR_PX;
    const MIN_PANEL   = LLMA_CONSTANTS.MIN_PANEL_PX;
    const MAX_PANEL   = LLMA_CONSTANTS.MAX_PANEL_PX;
    const BAR_WIDTH   = LLMA_CONSTANTS.SPLIT_BAR_PX;

    const attach = (bar, which) => {
        if (!bar) return;
        let dragging = false;

        let left = which == 'left';
        let isCode = () => !left && container.classList.contains('llma-code-mode');
        let prop = () => left ? '--llma-sidebar-w' : isCode() ? '--llma-code-w' : '--llma-chat-w';
        let key = () => left ? 'llma_sidebar_w' : isCode() ? 'llma_code_w' : 'llma_panel_w';
        let resize = width => {
            let max = left ? MAX_SIDEBAR : isCode() ? Math.max(MIN_PANEL, container.clientWidth - 430 - leftBar.previousElementSibling.offsetWidth) : MAX_PANEL;
            let size = Math.max(left ? MIN_SIDEBAR : MIN_PANEL, Math.min(max, Math.round(width)));
            if (!left) {
                container.classList.remove('llma-wide');
                container.querySelector('.llma-wide-toggle')?.setAttribute('aria-pressed', 'false');
            }
            container.style.setProperty(prop(), size + 'px');
        };
        // The resize separator and collapse button are independent keyboard controls.
        let handle = document.createElement('div');
        handle.className = 'llma-resize-handle';
        bar.prepend(handle);
        handle.tabIndex = 0;
        handle.setAttribute('role', 'separator');
        handle.setAttribute('aria-orientation', 'vertical');
        handle.setAttribute('aria-label', translate(left ? 'Resize conversations' : 'Resize panel'));
        let pane = left ? bar.previousElementSibling : bar.nextElementSibling;
        new ResizeObserver(() => {
            handle.setAttribute('aria-valuenow', Math.round(100 * pane.offsetWidth / (container.clientWidth || 1)));
        }).observe(pane);
        handle.addEventListener('keydown', event => {
            if (event.target != handle || !['ArrowLeft', 'ArrowRight'].includes(event.key)) {
                return;
            }
            event.preventDefault();
            resize(pane.offsetWidth + ((event.key == 'ArrowRight') == left ? 24 : -24));
            localStorage.setItem(key(), parseInt(container.style.getPropertyValue(prop()), 10));
        });
        let onMove = e => {
            if (!dragging) {
                return;
            }
            let rect = container.getBoundingClientRect();
            resize(left ? e.clientX - rect.left : rect.right - e.clientX - BAR_WIDTH);
            e.preventDefault();
        };

        const onUp = () => {
            if (!dragging) return;
            dragging = false;
            bar.classList.remove('dragging');
            document.body.style.cursor = '';
            document.body.style.userSelect = '';
            document.removeEventListener('mousemove', onMove);
            document.removeEventListener('mouseup', onUp);
            let px = parseInt(container.style.getPropertyValue(prop()), 10);
            if (px > 0) {
                localStorage.setItem(key(), px);
            }
        };

        bar.addEventListener('mousedown', (e) => {
            if (e.button !== 0 || e.target.classList.contains('t2i-split-quickbutton')) return;
            // Uncollapse if collapsed — user is dragging to resize
            if (which === 'left' && container.classList.contains('sidebar-collapsed')) {
                container.classList.remove('sidebar-collapsed');
                localStorage.setItem('llma_sidebar_collapsed', 'false');
                const lb = document.getElementById('llma-split-left-btn');
                if (lb) lb.innerHTML = '&#x21DA;';
            } else if (which === 'right' && container.classList.contains('panel-collapsed')) {
                container.classList.remove('panel-collapsed');
                localStorage.setItem(llmaCodeMode.isCode ? 'llma_code_collapsed' : 'llma_panel_collapsed', 'false');
                const rb = document.getElementById('llma-split-right-btn');
                if (rb) rb.innerHTML = '&#x21DB;';
            }
            dragging = true;
            bar.classList.add('dragging');
            document.body.style.cursor = 'col-resize';
            document.body.style.userSelect = 'none';
            document.addEventListener('mousemove', onMove);
            document.addEventListener('mouseup', onUp);
            e.preventDefault();
        });

        // Double-click to reset to default
        bar.addEventListener('dblclick', () => {
            container.style.removeProperty(prop());
            if (!left) {
                container.classList.remove('llma-wide');
                container.querySelector('.llma-wide-toggle')?.setAttribute('aria-pressed', 'false');
            }
            localStorage.removeItem(key());
        });
    };

    attach(leftBar,  'left');
    attach(rightBar, 'right');

    // Quickbutton toggle handlers
    const leftBtn  = document.getElementById('llma-split-left-btn');
    const rightBtn = document.getElementById('llma-split-right-btn');

    const applySidebarState = (collapsed) => {
        container.classList.toggle('sidebar-collapsed', collapsed);
        localStorage.setItem('llma_sidebar_collapsed', collapsed ? 'true' : 'false');
        if (leftBtn) {
            leftBtn.innerHTML = collapsed ? '&#x21DB;' : '&#x21DA;';
        }
    };

    const applyPanelState = (collapsed) => {
        container.classList.toggle('panel-collapsed', collapsed);
        localStorage.setItem(llmaCodeMode.isCode ? 'llma_code_collapsed' : 'llma_panel_collapsed', collapsed ? 'true' : 'false');
        if (rightBtn) {
            rightBtn.innerHTML = collapsed ? '&#x21DA;' : '&#x21DB;';
        }
    };

    // Restore persisted collapsed states
    const sidebarCollapsed = localStorage.getItem('llma_sidebar_collapsed') === 'true';
    // The assistant panel starts collapsed on a first visit: chat gets the width, and inline cards
    // already show generated content. Once the user opens or closes it, their choice sticks.
    let panelStored = localStorage.getItem(llmaCodeMode.isCode ? 'llma_code_collapsed' : 'llma_panel_collapsed');
    const panelCollapsed   = panelStored === null ? !llmaCodeMode.isCode : panelStored === 'true';
    if (sidebarCollapsed) { applySidebarState(true); }
    if (panelCollapsed)   { applyPanelState(true);   }

    if (leftBtn) {
        leftBtn.addEventListener('click', (e) => {
            e.preventDefault();
            e.stopPropagation();
            const isCollapsed = container.classList.contains('sidebar-collapsed');
            applySidebarState(!isCollapsed);
        });
    }
    if (rightBtn) {
        rightBtn.addEventListener('click', (e) => {
            e.preventDefault();
            e.stopPropagation();
            const isCollapsed = container.classList.contains('panel-collapsed');
            applyPanelState(!isCollapsed);
        });
    }
}

function llmaRenderAssistantPanel(assistantId) {
    // In code mode the right panel is the workspace's, not the assistant's.
    if (llmaCodeMode.isCode) {
        llmaCodeMode.renderPanel();
        return;
    }
    const inner = document.getElementById('llma-panel-inner');
    if (!inner) return;
    const assistant = LLMAState.assistants.find(a => a.id === assistantId);
    if (!assistant) { llmaRenderAssistantPanelEmpty(); return; }

    const icon  = llmaCategoryIcon(assistant.icon || assistant.category || 'chat');

    inner.innerHTML = `
        <div class="llma-panel-card">
            <div class="llma-panel-avatar" style="background:${llmaGradientBg(assistant.color)};">
                ${assistant.avatar ? `<img src="${llmaEscapeHtml(assistant.avatar)}" alt="">` : `<span>${icon}</span>`}
            </div>
            <div class="llma-panel-name">${llmaEscapeHtml(assistant.name)}</div>
            <div class="llma-panel-desc">${llmaEscapeHtml(assistant.description || '')}</div>
            <div class="llma-panel-actions">
                <button class="llma-panel-action-btn translate" type="button" data-action="edit">Edit</button>
                <button class="llma-panel-action-btn translate" type="button" data-action="switch">Switch</button>
                ${llmaCharacterPortraitUrl(assistant) ? '<button class="llma-panel-action-btn translate" type="button" data-action="attach-portrait">Attach portrait</button>' : ''}
            </div>
        </div>
        <div class="llma-panel-memories">
            <div class="llma-mem-header">
                <span class="translate">Capabilities</span>
            </div>
            <div class="llma-memory-chips">
                ${assistant.instructions?.chat ? '<span class="llma-mem-chip translate">Chat</span>' : ''}
                ${assistant.instructions?.vision ? '<span class="llma-mem-chip translate">Vision</span>' : ''}
                ${assistant.instructions?.caption ? '<span class="llma-mem-chip translate">Caption</span>' : ''}
                ${assistant.instructions?.prompt ? '<span class="llma-mem-chip translate">Prompt</span>' : ''}
                ${assistant.instructions?.randomprompt ? '<span class="llma-mem-chip translate">Random</span>' : ''}
                ${assistant.instructions?.companion ? '<span class="llma-mem-chip translate">Companion</span>' : ''}
            </div>
        </div>
        <div class="llma-panel-assets">
            <div class="llma-panel-assets-header">
                <span class="translate">Assets</span>
                <span class="llma-asset-count" id="llma-asset-count">0</span>
            </div>
            <div class="llma-asset-list" id="llma-asset-list"></div>
        </div>`;
    if (typeof applyTranslations === 'function') applyTranslations(inner);

    // Wire the panel actions (no inline handlers — CSP-clean).
    inner.querySelector('[data-action="edit"]')?.addEventListener('click', () => {
        llmaInstructions.edit(assistantId);
    });
    inner.querySelector('[data-action="switch"]')?.addEventListener('click', () => llmaShowWelcome());
    inner.querySelector('[data-action="attach-portrait"]')?.addEventListener('click', () => llmaAttachCharacterPortrait(assistant));

    // Populate the freshly-created asset list (derived from current messages)
    if (typeof llmaRenderAssetSidebar === 'function') {
        llmaRenderAssetSidebar();
    }
}

/** Only profiles with a character sheet and an uploaded Swarm portrait can attach it. */
function llmaCharacterPortraitUrl(assistant) {
    if (!assistant?.avatar || !Object.keys(assistant.characterSheet || {}).length) return null;
    try {
        const url = new URL(assistant.avatar, window.location.origin);
        return url.origin === window.location.origin && /^\/(View|Output)\/(?:[^/]+\/)?llm_assistant\/avatars\/[^/]+$/.test(url.pathname) ? url : null;
    } catch {
        return null;
    }
}

/** Add the portrait to the composer. It is sent only if the user sends the message. */
async function llmaAttachCharacterPortrait(assistant) {
    const url = llmaCharacterPortraitUrl(assistant);
    if (!url) return;
    const threadId = LLMAState.activeThreadId;
    try {
        const response = await fetch(url, { mode: 'same-origin', redirect: 'error' });
        if (!response.ok) throw new Error('Portrait unavailable');
        const data = await response.blob();
        if (!data.type.startsWith('image/')) throw new Error('Portrait unavailable');
        if (LLMAState.activeThreadId !== threadId || (LLMAState.activeThreadAssistantId || LLMAState.activeAssistantId) !== assistant.id) return;
        if (LLMAState.attachedImage) {
            llmaShowToast(translate('Remove the current attachment before adding the portrait.'), 'info');
            return;
        }
        await llmaHandleAttach(new File([data], url.pathname.split('/').pop(), { type: data.type }));
    } catch {
        llmaShowToast(translate('Could not attach this portrait.'), 'error');
    }
}

function llmaRenderAssistantPanelEmpty() {
    if (llmaCodeMode.isCode) {
        llmaCodeMode.renderPanel();
        return;
    }
    const inner = document.getElementById('llma-panel-inner');
    if (inner) inner.innerHTML = `<div class="llma-panel-empty">${translate('Select an assistant to see details.')}</div>`;
}

// Fires a background request to get an exact token count for the current thread's
// full message history and patches LLMAState.exactTokenCount when it lands.
// Fire-and-forget — safe to call without awaiting. If the active LLM backend
// cannot tokenize (not loaded / wrong backend type), the server returns the same
// heuristic and this stays as an approximation.
async function llmaRefreshExactTotalTokens() {
    const msgs = LLMAState.messages || [];
    if (msgs.length === 0) {
        LLMAState.exactTokenCount = 0;
        LLMAState.exactTokenCountForLen = 0;
        llmaUpdateContextBar();
        return;
    }
    // Snapshot length so we can invalidate if more messages land while we're waiting.
    const snapshotLen = msgs.length;
    const payload = { messages: msgs.map(m => ({ role: m.role, content: m.content || '' })) };
    try {
        const result = await llmaRequest('LLMAssistantCountTokens', payload);
        if (!result || result.success === false) return;
        // Only apply if the conversation hasn't moved on since we requested.
        if ((LLMAState.messages || []).length !== snapshotLen) return;
        // The count is of the messages' own words; attached documents are estimated on top, and the figure is then an estimate.
        const documentTokens = llmaChatDocuments.tokens(msgs);
        LLMAState.exactTokenCount = (Number(result.count) || 0) + documentTokens;
        LLMAState.exactTokenCountForLen = snapshotLen;
        LLMAState.exactTokenCountIsExact = !!result.exact && documentTokens == 0;
        llmaUpdateContextBar();
    } catch {
        // Silent — heuristic stays.
    }
}

// -- User profile (per-user memory) --
// The profile (a small summary of the user's memory notes) is strictly per-user and kept server-side (see MemoryService).
// We cache it here so the welcome hero can personalize without an extra round-trip.
async function llmaLoadUserProfile() {
    try {
        const result = await llmaRequest('LLMAssistantGetUserProfile', {});
        LLMAState.userProfile = result?.profile || null;
    } catch {
        LLMAState.userProfile = null;
    }
}

// -- Personalized Welcome Hero --
// Builds the avatar + greeting + rotating tip block at the top of the welcome screen.
// Picks a random tip every call (per user preference). Greeting wording adapts to
// what we know about the user from their memory profile.
function llmaRenderPersonalizedWelcome() {
    const hero = document.getElementById('llma-welcome-hero');
    if (!hero) return;

    // Pick a featured assistant: prefer the active one, then the last-used,
    // otherwise the first available. The hero is hidden if there are zero assistants.
    const assistant = LLMAState.assistants.find(a => a.id === LLMAState.activeAssistantId)
        || LLMAState.assistants[0];
    if (!assistant) {
        hero.style.display = 'none';
        return;
    }

    const profile     = LLMAState.userProfile || {};
    const userName    = (profile.preferredName || '').trim();
    const currentWork = (profile.currentWork || '').trim();
    const asstName    = assistant.name || translate('Assistant');

    // Greeting strategy:
    //  - Have name + currentWork → familiar "still working on X?" line
    //  - Have name only          → friendly welcome back
    //  - First-time user         → introductory ask-for-name
    //  - Otherwise               → neutral how-can-i-help
    let heading;
    let sub;
    if (userName && currentWork) {
        heading = `Welcome back, ${llmaEscapeHtml(userName)}.`;
        sub     = `I'm ${llmaEscapeHtml(asstName)}. Still working on <em>${llmaEscapeHtml(currentWork)}</em>?`;
    } else if (userName) {
        heading = `Welcome back, ${llmaEscapeHtml(userName)}.`;
        sub     = `I'm ${llmaEscapeHtml(asstName)}. What are we working on today?`;
    } else if (LLMAState.userProfile === null || (!profile.preferredName && !profile.bio && !profile.noteCount)) {
        heading = `Hi, I'm ${llmaEscapeHtml(asstName)}.`;
        sub     = translate(`Tell me what to call you and what you're working on — I'll remember it for next time.`);
    } else {
        heading = `Hi, I'm ${llmaEscapeHtml(asstName)}.`;
        sub     = translate(`How can I help you today?`);
    }

    // Pick a fresh tip on every render.
    const tip = translate(LLMA_WELCOME_TIPS[Math.floor(Math.random() * LLMA_WELCOME_TIPS.length)]);

    // Avatar: real image if assigned, otherwise gradient + category icon.
    const icon = llmaCategoryIcon(assistant.icon || assistant.category || 'chat');
    const avatarHtml = assistant.avatar
        ? `<img class="llma-welcome-avatar-img" src="${llmaEscapeHtml(assistant.avatar)}" alt="${llmaEscapeHtml(asstName)}">`
        : `<div class="llma-welcome-avatar-gradient" style="background:${llmaGradientBg(assistant.color)};"><span class="llma-welcome-avatar-icon">${icon}</span></div>`;

    // Layout: avatar on the left, a chat-style speech bubble on the right (with a
    // little tail pointing back at the avatar) so the greeting visually reads as
    // the assistant *talking to* the user. The rotating tip is rendered as a
    // separate, lighter system note below the bubble.
    hero.innerHTML = `
        <div class="llma-welcome-avatar" title="${llmaEscapeHtml(asstName)}">${avatarHtml}</div>
        <div class="llma-welcome-text">
            <div class="llma-welcome-bubble">
                <div class="llma-welcome-bubble-name">${llmaEscapeHtml(asstName)}</div>
                <h1 class="llma-welcome-heading">${heading}</h1>
                <p class="llma-welcome-sub">${sub}</p>
            </div>
            <div class="llma-welcome-tip"><span class="llma-welcome-tip-icon">💡</span><span class="llma-welcome-tip-text">${tip}</span></div>
        </div>`;
    hero.style.display = '';
}

// -- Empty-chat greeting --
// Renders the personalized greeting block that sits above the input box when
// the active thread has zero messages. The block shows the active assistant's
// circular avatar, their name, and a greeting that adapts to the user's
// memory profile (preferred name + current work). Hidden automatically as
// soon as the thread has any messages.
function llmaRenderEmptyChatGreeting() {
    const greet = document.getElementById('llma-empty-greeting');
    if (!greet) return;

    if (LLMAState.messages && LLMAState.messages.length > 0) {
        greet.style.display = 'none';
        greet.innerHTML = '';
        return;
    }

    const assistant = LLMAState.assistants.find(a => a.id === LLMAState.activeAssistantId)
        || LLMAState.assistants[0];
    if (!assistant) {
        greet.style.display = 'none';
        return;
    }

    const profile     = LLMAState.userProfile || {};
    const userName    = (profile.preferredName || '').trim();
    const currentWork = (profile.currentWork || '').trim();
    const asstName    = assistant.name || translate('Assistant');

    // Greeting strategy mirrors the welcome hero so the assistant feels
    // consistent across both surfaces. Description fallback gives the
    // assistant a "voice" even on first contact.
    let heading;
    let sub;
    // The name in the heading is accent-coloured (replaces the separate uppercase name label above).
    if (userName && currentWork) {
        heading = `Welcome back, <span class="llma-greeting-accent">${llmaEscapeHtml(userName)}</span>.`;
        sub     = `Still working on <em>${llmaEscapeHtml(currentWork)}</em>? I'm ready when you are.`;
    } else if (userName) {
        heading = `Hey <span class="llma-greeting-accent">${llmaEscapeHtml(userName)}</span> — what should we work on?`;
        sub     = assistant.description
            ? llmaEscapeHtml(assistant.description)
            : `I'm ${llmaEscapeHtml(asstName)}. Ask me anything.`;
    } else {
        heading = `Hi, I'm <span class="llma-greeting-accent">${llmaEscapeHtml(asstName)}</span>. How can I help?`;
        sub     = assistant.description
            ? llmaEscapeHtml(assistant.description)
            : translate(`Tell me what to call you and what you're working on — I'll remember it next time.`);
    }

    const icon = llmaCategoryIcon(assistant.icon || assistant.category || 'chat');
    const avatarInner = assistant.avatar
        ? `<img src="${llmaEscapeHtml(assistant.avatar)}" alt="${llmaEscapeHtml(asstName)}">`
        : `<span class="llma-greet-icon">${icon}</span>`;
    const avatarStyle = assistant.avatar ? '' : ` style="background:${llmaGradientBg(assistant.color)};"`;

    greet.innerHTML = `
        <div class="llma-empty-greeting-avatar"${avatarStyle}>${avatarInner}</div>
        <h2 class="llma-empty-greeting-heading">${heading}</h2>
        <p class="llma-empty-greeting-sub">${sub}</p>`;
    greet.style.display = '';
}

// -- Welcome Screen Assistant Grid --
// Renders placeholder skeleton cards in the welcome gallery — used during the very first
// data fetch so the page never sits blank. Replaced by llmaRenderWelcomeAssistants() as soon
// as the real assistant list arrives.
function llmaRenderWelcomeSkeleton() {
    const grid = document.getElementById('llma-assistant-grid');
    if (!grid) return;
    let html = '';
    for (let i = 0; i < 4; i++) {
        html += `
            <div class="llma-asst-card skeleton" aria-hidden="true">
                <div class="llma-card-visual"></div>
                <div class="llma-card-body">
                    <div class="llma-card-name">${translate('loading')}</div>
                    <div class="llma-card-desc">${translate('loading description')}</div>
                </div>
            </div>`;
    }
    grid.innerHTML = html;
}

// Renders the welcome banner that sits between the personalized hero and the assistant grid.
// Three states, in priority order:
//   1. Hard load failure on any of (assistants, models, tools) -> red banner + Retry
//   2. Empty model list -> setup guidance for Server > Backends
//   3. All clean -> banner hidden
// Re-runs the loads on Retry and re-renders. The "Open Server > Backends" link defers to whatever
// host hooks the user has wired up via `llma-open-backends-href` on the banner (override target).
function llmaRenderWelcomeBanner() {
    const banner = document.getElementById('llma-welcome-banner');
    if (!banner) return;
    const errs = LLMAState.loadErrors || {};
    const hardError = errs.assistants || errs.models || errs.tools;
    if (hardError) {
        const which = errs.assistants ? 'assistants' : (errs.models ? 'models' : 'tools');
        banner.className = 'llma-welcome-banner error';
        banner.innerHTML = `
            <span class="llma-banner-icon" aria-hidden="true">⚠</span>
            <span class="llma-banner-text">${translate("Couldn't load")} ${which}: <em>${llmaEscapeHtml(hardError)}</em></span>
            <button class="basic-button llma-banner-retry" type="button">${translate('Retry')}</button>`;
        banner.style.display = '';
        banner.querySelector('.llma-banner-retry')?.addEventListener('click', llmaRetryWelcomeLoads);
        return;
    }
    if (LLMAState.noBackendsRunning) {
        banner.className = 'llma-welcome-banner info';
        banner.innerHTML = `
            <span class="llma-banner-icon" aria-hidden="true">💡</span>
            <span class="llma-banner-text">${translate('No chat models found. Check <strong>LLM: Local</strong> or <strong>LLM: Remote</strong> under <strong>Server &rsaquo; Backends</strong> with Show Advanced off.')}</span>
            <button class="basic-button llma-banner-retry" type="button">${translate('Retry')}</button>`;
        banner.style.display = '';
        banner.querySelector('.llma-banner-retry')?.addEventListener('click', llmaRetryWelcomeLoads);
        return;
    }
    banner.style.display = 'none';
    banner.innerHTML = '';
}

// Re-runs the three welcome-dependent loads in parallel, then re-renders. Toasts on completion
// so the user gets confirmation that Retry actually did something (silent retries feel broken).
async function llmaRetryWelcomeLoads() {
    const banner = document.getElementById('llma-welcome-banner');
    if (banner) {
        banner.classList.add('loading');
        const btn = banner.querySelector('.llma-banner-retry');
        if (btn) { btn.disabled = true; btn.textContent = translate('Retrying…'); }
    }
    await Promise.all([
        llmaLoadAssistants(),
        llmaLoadModels(),
        typeof llmaLoadTools === 'function' ? llmaLoadTools() : Promise.resolve(),
    ]);
    llmaRenderWelcomeAssistants();
    const stillError = LLMAState.loadErrors.assistants || LLMAState.loadErrors.models || LLMAState.loadErrors.tools;
    if (stillError) {
        llmaShowToast('Still failing — check that the server is running.', 'error');
    } else if (LLMAState.noBackendsRunning) {
        llmaShowToast('No chat models found. Check LLM: Local or LLM: Remote in Server > Backends.', 'info');
    } else {
        llmaShowToast('Reloaded.', 'info');
    }
}

function llmaRenderWelcomeAssistants() {
    // Refresh the personalized hero alongside the gallery so the tip rotates
    // each time the user lands on / returns to the welcome view.
    llmaRenderPersonalizedWelcome();
    // Refresh the load-error / no-backend banner before the gallery so users see actionable
    // feedback (instead of just a blank grid) when assistants/models/tools failed to fetch.
    llmaRenderWelcomeBanner();

    const grid = document.getElementById('llma-assistant-grid');
    if (!grid) return;

    // Empty-state card: the assistants list is legitimately empty (no error) AND not still loading
    // (the skeleton placeholder cleared). Distinct from the load-error banner above so users know
    // there's nothing to pick — the path forward is to create one.
    const isEmpty = (LLMAState.assistants?.length ?? 0) === 0;
    const hasLoadError = LLMAState.loadErrors?.assistants;
    if (isEmpty && !hasLoadError) {
        grid.innerHTML = `
            <div class="llma-asst-empty">
                <div class="llma-asst-empty-icon" aria-hidden="true">✨</div>
                <h3 class="llma-asst-empty-title">${translate('No assistants yet')}</h3>
                <p class="llma-asst-empty-desc">${translate('Create your first assistant to start chatting. You can give it a name, a system prompt, and a set of tools.')}</p>
                <button class="basic-button llma-asst-empty-cta" type="button">${translate('Create your first assistant')}</button>
            </div>`;
        grid.querySelector('.llma-asst-empty-cta')?.addEventListener('click', () => {
            llmaOpenSettings();
            setTimeout(() => {
                document.querySelector('.llma-modal-tab[data-tab="assistants"]')?.click();
                llmaOpenCreateEditor();
            }, 100);
        });
        return;
    }

    let html = '';
    for (const a of LLMAState.assistants) {
        const icon  = llmaCategoryIcon(a.icon || a.category || 'chat');
        const isActive = a.id === LLMAState.activeAssistantId;
        let access = llmaToolAccess(a, a._effectiveToolsEnabled ?? (a.toolsEnabled !== false));
        html += `
            <div class="llma-asst-card${isActive ? ' active-card' : ''}" data-assistant-id="${llmaEscapeHtml(a.id)}"
                 tabindex="0" role="button">
                <div class="llma-card-visual">
                    ${a.avatar
                        ? `<img class="llma-card-img" src="${llmaEscapeHtml(a.avatar)}" alt="">`
                        : `<div class="llma-card-gradient" style="background:${llmaGradientBg(a.color)};"><span class="llma-card-icon">${icon}</span></div>`}
                </div>
                <div class="llma-card-body">
                    <div class="llma-card-name">${llmaEscapeHtml(a.name)}</div>
                    <div class="llma-card-desc">${llmaEscapeHtml(a.description || '')}</div>
                    <span class="llma-card-badge">${llmaEscapeHtml(a.icon || a.category || 'chat')}</span>
                    <span class="llma-card-badge${access.external ? ' llma-external-tools' : ''}" title="${llmaEscapeHtml(access.title)}">${access.external ? '↗ ' : ''}${llmaEscapeHtml(access.label)}</span>
                </div>
            </div>`;
    }

    // Create new card
    html += `
        <div class="llma-asst-card create-card" tabindex="0" role="button">
            <div class="llma-card-visual"><span class="llma-create-plus">+</span></div>
            <div class="llma-card-body">
                <div class="llma-card-name">${translate('Create New')}</div>
                <div class="llma-card-desc">${translate('Build a custom assistant')}</div>
            </div>
        </div>`;

    grid.innerHTML = html;

    // Bind click events
    grid.querySelectorAll('.llma-asst-card:not(.create-card)').forEach(card => {
        card.addEventListener('click', () => {
            const asstId = card.dataset.assistantId;
            llmaStartChatWithAssistant(asstId);
        });
        card.addEventListener('keydown', (e) => {
            if (e.key === 'Enter' || e.key === ' ') {
                e.preventDefault();
                card.click();
            }
        });
    });

    grid.querySelector('.create-card')?.addEventListener('click', () => {
        llmaOpenSettings();
        setTimeout(() => {
            document.querySelector('.llma-modal-tab[data-tab="assistants"]')?.click();
            llmaOpenCreateEditor();
        }, 100);
    });
}

// -- Assistant preferences and management --
let LLMA_SETTINGS_SAVE_TABS = ['general', 'attachments', 'images', 'companion'];
let llmaSettingsBaseline = {};
let llmaSettingsDirty = false;
let llmaSaveProgress = '';

/** Capture the rendered values, since some inherited values have no literal saved counterpart. */
function llmaStartSettingsDraft() {
    llmaWriteSettingsToModal();
    llmaSettingsForms.refresh();
    llmaSaveProgress = '';
    llmaImageTools.clear();
    llmaCoreBridge.renderSettingsLinks();
    llmaSettingsBaseline = llmaReadSettingsFromModal();
    llmaSettingsDirty = false;
}

/** Keep independent editors out of the general save path. Reset is available only on General. */
function llmaUpdateSettingsFooter() {
    let tab = document.querySelector('.llma-modal-tab.active')?.dataset.tab;
    let footer = document.querySelector('.llma-settings-footer');
    let save = document.getElementById('llma-settings-save');
    if (!footer || !save) return;
    let changed = llmaSettingsDirty || llmaUsageSettings.dirty;
    let canSave = LLMA_SETTINGS_SAVE_TABS.includes(tab) || changed;
    document.getElementById('llma-settings-reset-shared').style.display = LLMAState.canWriteShared ? '' : 'none';
    let status = document.getElementById('llma-preferences-status');
    let label = llmaImageTools.sharedChanged ? 'Includes a server limit for everyone'
        : changed ? 'Unsaved preferences' : 'My preferences';
    status.textContent = llmaSaveProgress || translate(label);
    save.textContent = translate(llmaHasEditorDraft() ? 'Save preferences' : 'Save & return');
    footer.style.display = canSave ? '' : 'none';
}

function llmaSetupSettingsPage() {
    const overlay  = document.getElementById('llma-settings-overlay');
    const close    = document.getElementById('llma-settings-close');
    const save     = document.getElementById('llma-settings-save');
    const resetBtn = document.getElementById('llma-settings-reset');

    if (close)   close.addEventListener('click', llmaCloseSettings);
    llmaSettingsNavigation.setup(overlay);
    document.getElementById('llma-reload-image-models').addEventListener('click', () => llmaImageTools.refresh());

    for (let id of ['llma-settings-general-form', 'llma-settings-companion-form', 'llma-settings-context-form', 'llma-settings-attachments-form', 'llma-settings-images-form']) {
        let form = document.getElementById(id);
        for (let event of ['input', 'change']) {
            form?.addEventListener(event, () => {
                llmaSaveProgress = '';
                llmaSettingsDirty = Object.keys(llmaSettingsChanges(llmaSettingsBaseline, llmaReadSettingsFromModal())).length > 0 || llmaImageTools.dirty;
            });
        }
    }
    // Heard after the field's own handler, which is what marks the price table as changed.
    for (let event of ['input', 'change', 'click']) {
        overlay?.addEventListener(event, llmaUpdateSettingsFooter);
    }

    save?.addEventListener('click', async () => {
        if (overlay.inert) return;
        overlay.inert = true;
        let committed = [];
        llmaSaveProgress = '';
        try {
            let draft = llmaReadSettingsFromModal();
            let patch = llmaSettingsChanges(llmaSettingsBaseline, draft);
            if (patch.companion?.corner) await llmaFlushCompanionChanges();
            if (!(await llmaSaveSettings(patch))) return;
            if (Object.keys(patch).length) committed.push(translate('preferences'));
            // A retry after a partial save must not resend already committed values.
            llmaSettingsBaseline = draft;
            llmaSettingsDirty = llmaImageTools.dirty;
            llmaApplySettingsToState();
            if (llmaUsageSettings.dirty) {
                if (!(await llmaUsageSettings.saveIfDirty())) {
                    llmaSaveProgress = llmaPartialSaveMessage(committed, 'Cost settings');
                    return;
                }
                committed.push(translate('cost settings'));
            }
            if (!(await llmaImageTools.save())) {
                llmaSaveProgress = llmaPartialSaveMessage(committed, 'Image generation');
                return;
            }
            llmaSettingsDirty = false;
        }
        finally {
            overlay.inert = false;
            llmaUpdateSettingsFooter();
            save.focus();
        }
        if (llmaHasEditorDraft()) {
            llmaShowToast('Preferences saved. Save your other edits separately.', 'success');
        }
        else if (llmaCloseSettings()) llmaShowToast('Settings saved', 'success');
    });

    async function resetDefaults(shared) {
        if (overlay.inert || (shared && !LLMAState.canWriteShared)) return;
        let message = shared
            ? translate('Reset shared defaults for every user? This removes shared assistants, tool changes, instructions, hooks, MCP servers and image limits. Personal settings and allowed workspace folders are kept.')
            : translate('Reset my personal settings? This removes my assistants, tool changes, model overrides, hooks, style overrides, prices and workspace trust. Chats, the current model selection, memories, documents, tasks and shared defaults are kept.');
        if (llmaSettingsDirty || llmaUsageSettings.dirty || llmaContextProfiles.dirty) {
            message += '\n\n' + translate('This will also discard unsaved edits, including personal changes.');
        }
        if (!confirm(message)) return;
        overlay.inert = true;
        try {
            if (!shared) {
                await Promise.all([llmaFlushCompanionChanges(), llmaPromptStyles.pendingStyleChange]);
                // A second price revision may start as soon as the preceding write settles.
                while (llmaUsageSettings.pendingSave) await llmaUsageSettings.pendingSave.result;
            }
            let reply = await llmaUserAction(() => llmaRequest('LLMAssistantResetSettings', { scope: shared ? 'shared' : 'personal' }), translate('Reset failed'));
            if (!reply?.success) return;
            await Promise.all([llmaLoadSettings(), llmaLoadAssistants()]);
            llmaStartSettingsDraft();
            llmaApplySettingsToState();
            llmaUsageSettings.discard();
            llmaContextProfiles.dirty = false;
            llmaRenderAssistantList();
            if (LLMAState.activeAssistantId) llmaRenderAssistantPanel(LLMAState.activeAssistantId);
            llmaRenderWelcomeAssistants();
            llmaShowToast(shared ? 'Shared defaults reset' : 'Personal settings reset', 'success');
        }
        finally {
            overlay.inert = false;
            llmaUpdateSettingsFooter();
        }
    }
    resetBtn?.addEventListener('click', () => resetDefaults(false));
    document.getElementById('llma-settings-reset-shared')?.addEventListener('click', () => resetDefaults(true));


    // Assistant editor buttons
    document.getElementById('llma-create-asst-btn')?.addEventListener('click', llmaOpenCreateEditor);
    // Starter template dropdown — populated lazily on first use, cloned into the editor on pick.
    const tmplSelect = document.getElementById('llma-template-select');
    if (tmplSelect) {
        tmplSelect.addEventListener('focus', llmaPopulateTemplatesDropdown, { once: true });
        tmplSelect.addEventListener('change', () => {
            const id = tmplSelect.value;
            if (!id) return;
            llmaOpenEditorFromTemplate(id);
            tmplSelect.value = '';
        });
    }
    document.getElementById('llma-asst-prompt-addendum')?.addEventListener('change', () => {
        LLMAState._editingPromptAddendumTouched = true;
        llmaRefreshPromptAddendumBox();
    });
    document.getElementById('llma-asst-extends')?.addEventListener('change', llmaRefreshPromptAddendumBox);
    document.getElementById('llma-asst-extends')?.addEventListener('change', llmaRefreshAutoEnhanceHint);
    document.getElementById('llma-asst-extends')?.addEventListener('change', llmaRefreshRoleplayBox);
    document.getElementById('llma-asst-memory-extraction')?.addEventListener('change', () => { LLMAState._editingMemoryExtractionTouched = true; });
    document.getElementById('llma-asst-roleplay')?.addEventListener('change', () => {
        LLMAState._editingRoleplayTouched = true;
        LLMAState._editingRoleplayClear = false;
        llmaRefreshRoleplayBox();
    });
    document.getElementById('llma-asst-roleplay-inherit')?.addEventListener('click', () => {
        LLMAState._editingRoleplayOwn = false;
        LLMAState._editingRoleplayTouched = false;
        LLMAState._editingRoleplayClear = true;
        llmaRefreshRoleplayBox();
    });
    document.getElementById('llma-memory-toggle-btn')?.addEventListener('click', llmaToggleThreadMemory);
    document.getElementById('llma-memory-pause-btn')?.addEventListener('click', llmaToggleMemoryPause);
    document.getElementById('llma-asst-tools-enabled')?.addEventListener('change', (e) => {
        llmaUpdateAssistantToolsChecklistState(e.target.checked);
    });
    document.getElementById('llma-asst-save')?.addEventListener('click', llmaSaveAssistantFromEditor);
    document.getElementById('llma-asst-scope-shared')?.addEventListener('change', llmaRefreshAssistantScope);
    document.getElementById('llma-asst-delete')?.addEventListener('click', () => llmaDeleteAssistant(llmaEditingAsstId));
    document.getElementById('llma-asst-cancel')?.addEventListener('click', llmaCancelAssistantEditor);
    document.getElementById('llma-editor-close')?.addEventListener('click', llmaCancelAssistantEditor);

    llmaSetupAvatarUpload();
    llmaSetupInstrTabs();
    llmaSetupToolsTab();
}

function llmaOpenSettings() {
    const overlay = document.getElementById('llma-settings-overlay');
    if (!overlay || overlay.style.display != 'none') return;
    llmaStartSettingsDraft();
    llmaRenderAssistantList();
    llmaContextProfiles.model = null;
    llmaSettingsNavigation.open();
}

/** A partial save is never reported as complete. Name the independent section that still needs attention. */
function llmaPartialSaveMessage(committed, failed) {
    let success = committed.length ? translate('Saved {0}.').replace('{0}', committed.join(', ')) + ' ' : '';
    return success + translate('Could not save {0}.').replace('{0}', translate(failed));
}

/** These drafts have separate save actions and must stay open after saving preferences. */
function llmaHasEditorDraft() {
    return llmaMemorySettings.dirty || llmaContextProfiles.dirty || (llmaAsstEditorIsOpen() && llmaAssistantEditorDirty())
        || (llmaToolEditorIsOpen() && llmaToolDraftDirty());
}

/** The mobile section list temporarily hides the active editor without discarding its draft. */
function llmaAsstEditorIsOpen() {
    return document.getElementById('llma-settings-assistants')?.style.display != 'none'
        && document.getElementById('llma-asst-editor')?.style.display != 'none';
}

function llmaToolEditorIsOpen() {
    return document.getElementById('llma-settings-tools')?.style.display != 'none'
        && document.getElementById('llma-tool-editor')?.style.display != 'none';
}

/** All exits, including core links and Escape, must keep unsaved work unless the user agrees. */
function llmaCloseSettings() {
    const overlay = document.getElementById('llma-settings-overlay');
    if (overlay?.inert) return false;
    if ((llmaSettingsDirty || llmaHasEditorDraft() || llmaUsageSettings.dirty) && !confirm(translate('Discard unsaved changes?'))) {
        return false;
    }
    llmaSettingsDirty = false;
    llmaSettingsNavigation.close();
    llmaMemorySettings.discardEdit();
    document.getElementById('llma-asst-editor').style.display = 'none';
    document.getElementById('llma-tool-editor').style.display = 'none';
    llmaContextProfiles.dirty = false;
    llmaUsageSettings.discard();
    // The main switch, the entry point switches, a model rule or an assistant may have changed.
    if (llmaPromptStyles.pendingStyleChange) {
        llmaPromptStyles.pendingStyleChange.then(() => llmaRewriteControls.refresh());
    }
    else {
        llmaRewriteControls.refresh();
    }
    return true;
}

// -- Focus trap --
// Keyboard accessibility: while a modal is open, Tab cycles between focusable elements
// inside it. Without this, Tab walks into the underlying tab UI and the user loses track.
// Pure DOM helper — installs / removes a single listener stored on the element via dataset.
const LLMA_FOCUSABLE_SELECTOR = 'a[href], button:not([disabled]), textarea:not([disabled]), input:not([disabled]):not([type="hidden"]), select:not([disabled]), [tabindex]:not([tabindex="-1"])';

function llmaInstallFocusTrap(modal) {
    if (!modal || modal._llmaFocusTrap) return;
    const handler = (e) => {
        if (e.key !== 'Tab') return;
        const focusable = Array.from(modal.querySelectorAll(LLMA_FOCUSABLE_SELECTOR))
            .filter(el => el.offsetParent !== null);
        if (focusable.length === 0) return;
        const first = focusable[0];
        const last  = focusable[focusable.length - 1];
        if (e.shiftKey && document.activeElement === first) {
            e.preventDefault();
            last.focus();
        } else if (!e.shiftKey && document.activeElement === last) {
            e.preventDefault();
            first.focus();
        }
    };
    modal.addEventListener('keydown', handler);
    modal._llmaFocusTrap = handler;
}

function llmaRemoveFocusTrap(modal) {
    if (!modal || !modal._llmaFocusTrap) return;
    modal.removeEventListener('keydown', modal._llmaFocusTrap);
    delete modal._llmaFocusTrap;
}

/** Collect the editable fields without changing the live settings until the server confirms a save. */
function llmaReadSettingsFromModal(draft = {}) {
    let defaults = LLMA_DEFAULT_SETTINGS.parameters;
    let g = draft.parameters ||= {};
    g.temperature        = llmaReadBoundedNumber('llma-s-temperature', defaults.temperature);
    g.maxTokens          = llmaReadBoundedInt('llma-s-max-tokens', defaults.maxTokens);
    g.topP               = llmaReadBoundedNumber('llma-s-top-p', defaults.topP);
    g.seed               = llmaReadBoundedInt('llma-s-seed', defaults.seed);
    g.maxContextMessages = llmaReadBoundedInt('llma-s-context', defaults.maxContextMessages);
    g.loops              = llmaReadBoundedInt('llma-s-loops', defaults.loops);
    g.imageMaxDimension  = llmaReadBoundedInt('llma-s-image-max', defaults.imageMaxDimension);
    llmaChatDocuments.readSettings(g);
    g.contextWindow      = llmaReadBoundedInt('llma-s-context-window', defaults.contextWindow);
    g.autoCompact        = document.getElementById('llma-s-auto-compact')?.checked ?? true;
    g.compactThreshold   = llmaReadBoundedNumber('llma-s-compact-threshold', defaults.compactThreshold);

    let u = draft.ui ||= {};
    u.markdownEnabled = document.getElementById('llma-s-markdown')?.checked ?? true;
    u.enterToSend     = document.getElementById('llma-s-enter-send')?.checked ?? true;
    u.showTokens      = document.getElementById('llma-s-show-tokens')?.checked ?? true;

    // Leave drag offsets and expanded state to the overlay.
    let companion = LLMA_DEFAULT_SETTINGS.companion;
    let c = draft.companion ||= {};
    c.enabled   = document.getElementById('llma-s-companion-enabled')?.checked ?? false;
    c.personaId = document.getElementById('llma-s-companion-persona')?.value ?? '';
    c.corner    = document.getElementById('llma-s-companion-corner')?.value ?? 'bottom-right';
    c.opacity   = llmaReadBoundedNumber('llma-s-companion-opacity', companion.opacity);
    c.buttons = c.buttons || {};
    c.buttons.ask                 = document.getElementById('llma-s-companion-btn-ask')?.checked ?? true;
    c.buttons.critique_last_image = document.getElementById('llma-s-companion-btn-critique')?.checked ?? true;
    c.buttons.help_with_prompt    = document.getElementById('llma-s-companion-btn-prompt')?.checked ?? true;
    c.buttons.suggest_preset      = document.getElementById('llma-s-companion-btn-preset')?.checked ?? true;
    c.buttons.explain_feature     = document.getElementById('llma-s-companion-btn-explain')?.checked ?? true;
    c.buttons.daily_tip           = document.getElementById('llma-s-companion-btn-tip')?.checked ?? true;
    c.chatter = c.chatter || {};
    c.chatter.quietMode      = document.getElementById('llma-s-companion-chat-quiet')?.checked ?? false;
    c.chatter.greeting       = document.getElementById('llma-s-companion-chat-greeting')?.checked ?? true;
    c.chatter.reactions      = document.getElementById('llma-s-companion-chat-reactions')?.checked ?? false;
    c.chatter.idle           = document.getElementById('llma-s-companion-chat-idle')?.checked ?? false;
    c.chatter.idleMinutes    = llmaReadBoundedInt('llma-s-companion-chat-idle-min', companion.chatter.idleMinutes);
    c.chatter.maxPerSession  = llmaReadBoundedInt('llma-s-companion-chat-cap', companion.chatter.maxPerSession);
    c.chatter.quietHours     = document.getElementById('llma-s-companion-chat-qh')?.checked ?? false;
    c.chatter.quietStart     = llmaReadBoundedInt('llma-s-companion-chat-qh-start', companion.chatter.quietStart);
    c.chatter.quietEnd       = llmaReadBoundedInt('llma-s-companion-chat-qh-end', companion.chatter.quietEnd);
    return draft;
}

function llmaWriteSettingsToModal() {
    let defaults = LLMA_DEFAULT_SETTINGS.parameters;
    let g = LLMAState.settings?.parameters || defaults;
    llmaSetEl('llma-s-temperature',         g.temperature        ?? defaults.temperature);
    llmaSetEl('llma-s-max-tokens',          g.maxTokens          ?? defaults.maxTokens);
    llmaSetEl('llma-s-top-p',               g.topP > 0 && g.topP <= 1 ? g.topP : defaults.topP);
    llmaSetEl('llma-s-seed',                g.seed               ?? -1);
    llmaSetEl('llma-s-context',             g.maxContextMessages ?? 0);
    llmaSetEl('llma-s-loops',               g.loops              ?? 0);
    llmaSetEl('llma-s-image-max',           g.imageMaxDimension  ?? 1536);
    llmaChatDocuments.writeSettings(g);
    llmaSetEl('llma-s-context-window',      g.contextWindow      ?? 0);
    llmaSetElChecked('llma-s-auto-compact', g.autoCompact        !== false);
    llmaSetEl('llma-s-compact-threshold',   g.compactThreshold   ?? 0.8);

    const u = LLMAState.settings?.ui || LLMA_DEFAULT_SETTINGS.ui;
    llmaSetElChecked('llma-s-markdown',     u.markdownEnabled !== false);
    llmaSetElChecked('llma-s-enter-send',   u.enterToSend     !== false);
    llmaSetElChecked('llma-s-show-tokens',  u.showTokens      !== false);

    // Companion section
    const c = LLMAState.settings?.companion || LLMA_DEFAULT_SETTINGS.companion;
    llmaSetElChecked('llma-s-companion-enabled', !!c.enabled);
    llmaSetEl('llma-s-companion-corner', c.corner ?? 'bottom-right');
    llmaSetEl('llma-s-companion-opacity', c.opacity ?? 0.95);
    llmaPopulateCompanionPersonaSelect(c.personaId ?? '');
    llmaSetElChecked('llma-s-companion-btn-ask',      c.buttons?.ask                 !== false);
    llmaSetElChecked('llma-s-companion-btn-critique', c.buttons?.critique_last_image !== false);
    llmaSetElChecked('llma-s-companion-btn-prompt',   c.buttons?.help_with_prompt    !== false);
    llmaSetElChecked('llma-s-companion-btn-preset',   c.buttons?.suggest_preset      !== false);
    llmaSetElChecked('llma-s-companion-btn-explain',  c.buttons?.explain_feature     !== false);
    llmaSetElChecked('llma-s-companion-btn-tip',      c.buttons?.daily_tip           !== false);

    const ch = c.chatter || LLMA_DEFAULT_SETTINGS.companion.chatter;
    llmaSetElChecked('llma-s-companion-chat-quiet',     !!ch.quietMode);
    llmaSetElChecked('llma-s-companion-chat-greeting',  ch.greeting !== false);
    llmaSetElChecked('llma-s-companion-chat-reactions', !!ch.reactions);
    llmaSetElChecked('llma-s-companion-chat-idle',      !!ch.idle);
    llmaSetEl('llma-s-companion-chat-idle-min', ch.idleMinutes ?? 8);
    llmaSetEl('llma-s-companion-chat-cap',      ch.maxPerSession ?? 5);
    llmaSetElChecked('llma-s-companion-chat-qh',         !!ch.quietHours);
    llmaSetEl('llma-s-companion-chat-qh-start', ch.quietStart ?? 22);
    llmaSetEl('llma-s-companion-chat-qh-end',   ch.quietEnd   ?? 8);
}

// Populates the Companion persona dropdown from the loaded assistants list. Selects
// the persisted personaId, or "" (= follow active assistant) when none is saved or the
// saved id is no longer valid (e.g. assistant was deleted).
function llmaPopulateCompanionPersonaSelect(selectedId) {
    const sel = document.getElementById('llma-s-companion-persona');
    if (!sel) return;
    const opts = [`<option value="">${translate('(Use my active assistant)')}</option>`];
    for (const a of (LLMAState.assistants || [])) {
        const id = llmaEscapeHtml(a.id);
        const name = llmaEscapeHtml(a.name || a.id);
        opts.push(`<option value="${id}">${name}</option>`);
    }
    sel.innerHTML = opts.join('');
    // Only restore the saved value if it still matches one of the options; otherwise blank.
    const exists = !selectedId || (LLMAState.assistants || []).some(a => a.id === selectedId);
    sel.value = exists ? (selectedId || '') : '';
    if (typeof autoSelectWidth == 'function') autoSelectWidth(sel);
}

function llmaApplySettingsToState() {
    LLMAState.markdownEnabled = LLMAState.settings?.ui?.markdownEnabled !== false;
    LLMAState.enterToSend     = LLMAState.settings?.ui?.enterToSend     !== false;
    LLMAState.showTokens      = LLMAState.settings?.ui?.showTokens      !== false;
    llmaUpdateSendHint();
    llmaUpdateContextBar();
    // Companion overlay lives outside the LLM Assistant tab — re-apply visibility / position
    // / opacity now that settings have been saved.
    if (typeof llmaCompanionApplySettings === 'function') {
        llmaCompanionApplySettings();
    }
}

// -- Assistant List in Settings --
function llmaRenderAssistantList() {
    const container = document.getElementById('llma-assistant-list');
    if (!container) return;

    if (LLMAState.assistants.length === 0) {
        container.innerHTML = `<div class="llma-empty-state">${translate('No assistants found.')}</div>`;
        return;
    }

    // Filter box: only worth showing once the list is long enough to need it.
    const filterEl = document.getElementById('llma-asst-filter');
    if (filterEl) {
        filterEl.style.display = LLMAState.assistants.length > 8 ? '' : 'none';
        if (filterEl.dataset.llmaBound != '1') {
            filterEl.dataset.llmaBound = '1';
            filterEl.addEventListener('input', () => llmaRenderAssistantList());
        }
    }
    const query = (filterEl && filterEl.style.display != 'none' ? filterEl.value : '').trim().toLowerCase();

    let html = '';
    for (const a of LLMAState.assistants) {
        if (query && !`${a.name} ${a.description || ''}`.toLowerCase().includes(query)) {
            continue;
        }
        const icon  = llmaCategoryIcon(a.icon || a.category || 'chat');
        const scopeBadge = a._scope === 'shared'
            ? ` <span class="llma-scope-badge llma-scope-shared" title="${translate('Shared — visible to all users on this instance')}">${translate('shared')}</span>`
            : (a._scope === 'personal' ? ` <span class="llma-scope-badge llma-scope-personal" title="${translate('Personal — only visible to you')}">${translate('personal')}</span>` : '');
        html += `
            <div class="llma-asst-list-item" data-asst-id="${llmaEscapeHtml(a.id)}">
                <div class="llma-list-avatar" style="background:${llmaGradientBg(a.color)};">
                    ${a.avatar ? `<img src="${llmaEscapeHtml(a.avatar)}" alt="">` : icon}
                </div>
                <div class="llma-list-info">
                    <div class="llma-list-name">${llmaEscapeHtml(a.name)}${a.isBuiltIn ? ` <span class="llma-builtin-badge">(${translate('built-in')})</span>` : ''}${scopeBadge}</div>
                    <div class="llma-list-desc">${llmaEscapeHtml(a.description || '')}</div>
                </div>
                <button class="llma-list-edit" data-asst-id="${llmaEscapeHtml(a.id)}">${translate('Edit')}</button>
            </div>`;
    }
    container.innerHTML = html || `<div class="llma-empty-state">${translate('No matching assistants.')}</div>`;

    container.querySelectorAll('.llma-list-edit').forEach(btn => {
        btn.addEventListener('click', (e) => {
            e.stopPropagation();
            const asstId = btn.dataset.asstId;
            const assistant = LLMAState.assistants.find(a => a.id === asstId);
            if (assistant) llmaShowAssistantEditor(assistant);
        });
    });
}

// -- Assistant Editor --
let llmaAssistantEditorSession = null;

/** Show who will see the changes before someone starts editing a shared assistant. */
function llmaRefreshAssistantScope() {
    let shared = document.getElementById('llma-asst-scope-shared').checked && LLMAState.canWriteShared;
    document.getElementById('llma-asst-scope-hint').textContent = shared
        ? translate('Saving changes the shared assistant for everyone on this server.')
        : translate('Changes to this assistant will be saved to your account only.');
}

/** Capture the save payload, including other instruction tabs but excluding the test prompt. */
function llmaAssistantPayload() {
    let name = document.getElementById('llma-asst-name').value.trim();
    let assistant = llmaReadAssistantDraft(name);
    let avatar = document.getElementById('llma-avatar-preview')?.dataset.avatarData;
    if (avatar) {
        assistant.avatar = avatar;
    }
    let shared = document.getElementById('llma-asst-scope-shared')?.checked && LLMAState.canWriteShared;
    return { assistant, scope: shared ? 'shared' : 'personal' };
}

function llmaAssistantEditorDirty() {
    return !!llmaAssistantEditorSession && document.getElementById('llma-asst-editor').style.display != 'none'
        && (!!llmaAssistantEditorSession.upload || llmaAssistantEditorSession.baseline != JSON.stringify(llmaAssistantPayload()));
}

function llmaCancelAssistantEditor() {
    if (llmaAssistantEditorDirty() && !confirm(translate('Discard unsaved changes to this assistant?'))) {
        return false;
    }
    document.getElementById('llma-asst-editor').style.display = 'none';
    llmaAssistantEditorSession = null;
    return true;
}

/** Open an editable starter with behavior suited to the selected purpose. */
function llmaOpenCreateEditor() {
    const role = document.getElementById('llma-profile-starter')?.value;
    const starters = {
        personal: {
            icon: 'chat',
            instructions: { chat: 'You are {{assistantName}}, a practical personal assistant. Help organize tasks, make decisions, and draft messages. Ask for details when they affect the result. Use relevant saved preferences when available.\n\n{{userProfile}}' },
            toolsEnabled: false,
            memoryExtraction: true
        },
        coding: {
            icon: 'code',
            instructions: { chat: 'You are {{assistantName}}, a coding partner. Inspect existing code before proposing changes. Keep edits focused, verify with tests when possible, and report exactly what was verified. Ask before destructive workspace changes.' },
            toolsEnabled: false,
            memoryExtraction: false
        },
        character: {
            icon: 'creative',
            instructions: { chat: 'Write as {{assistantName}} in a collaborative fictional scene. Stay in character, respect established events and the character sheet, and leave the other player free to act.' },
            roleplay: true,
            toolsEnabled: false,
            memoryExtraction: false
        }
    };
    llmaShowAssistantEditor(starters[role] || null, role);
}

// Lazy load: only ask the server for templates the first time the dropdown is interacted with.
let _llmaTemplateCache = null;
async function llmaPopulateTemplatesDropdown() {
    const sel = document.getElementById('llma-template-select');
    if (!sel) return;
    try {
        if (!_llmaTemplateCache) {
            const result = await llmaRequest('LLMAssistantGetStarterTemplates', {});
            _llmaTemplateCache = Array.isArray(result?.templates) ? result.templates : [];
        }
        // Replace options (preserving the placeholder).
        sel.innerHTML = `<option value="">${translate('Clone from template…')}</option>`;
        for (const tmpl of _llmaTemplateCache) {
            const opt = document.createElement('option');
            opt.value = tmpl.id;
            opt.textContent = tmpl.name + (tmpl.description ? ' — ' + tmpl.description : '');
            sel.appendChild(opt);
        }
    } catch {
        // Silent — the +Create button still works.
    }
}

// Clones the template into a fresh editor with a new id so the user can tweak before save.
function llmaOpenEditorFromTemplate(templateId) {
    if (!_llmaTemplateCache) return;
    const tmpl = _llmaTemplateCache.find(t => t.id === templateId);
    if (!tmpl) return;
    // Build a draft assistant from the template. Strip the template's id so we don't collide with
    // anything already saved; llmaShowAssistantEditor will assign a fresh one.
    const draft = JSON.parse(JSON.stringify(tmpl));
    delete draft.id;
    delete draft._scope;
    draft.isBuiltIn = false;
    llmaShowAssistantEditor(draft);
}

function llmaShowAssistantEditor(assistant, starter = null) {
    const editor = document.getElementById('llma-asst-editor');
    if (!editor || !llmaCancelAssistantEditor()) return;
    editor.style.display = '';
    // Pre-assign an id for new assistants so avatar upload can target a stable file before save.
    llmaEditingAsstId = assistant?.id || ('assistant-' + llmaGenerateId());

    const title = document.getElementById('llma-editor-title');
    if (title) title.textContent = assistant?.id ? `${translate('Edit:')} ${assistant.name}` : translate('New Assistant');

    // Overlay of a shared id => "Revert to default"; pure shared built-in => no delete button.
    const deleteBtn = document.getElementById('llma-asst-delete');
    if (deleteBtn) {
        const isOverlay = assistant?._scope === 'personal' && assistant?._hasSharedCounterpart;
        if (!assistant?.id || (assistant.isBuiltIn && !isOverlay)) {
            deleteBtn.style.display = 'none';
        }
        else {
            deleteBtn.style.display = '';
            deleteBtn.textContent = isOverlay ? translate('Revert to default') : (assistant._scope === 'shared' ? translate('Delete (shared)') : translate('Delete'));
        }
    }

    // Scope toggle: only admins (canWriteShared) see it. When editing an existing assistant,
    // pre-fill from its current scope so they can re-save to the same layer.
    const scopeWrap = document.getElementById('llma-asst-scope-toggle');
    const scopeCheckbox = document.getElementById('llma-asst-scope-shared');
    if (scopeWrap) {
        scopeWrap.style.display = LLMAState.canWriteShared ? '' : 'none';
    }
    if (scopeCheckbox) {
        // Built-ins default unchecked even for admins — an edit overlays instead of mutating the baseline.
        scopeCheckbox.checked = LLMAState.canWriteShared && assistant?._scope === 'shared' && !assistant?.isBuiltIn;
    }
    llmaRefreshAssistantScope();

    // Basic fields
    llmaSetEl('llma-asst-name', assistant?.name || '');
    llmaSetEl('llma-asst-desc', assistant?.description || '');

    const catSel = document.getElementById('llma-asst-category');
    if (catSel) catSel.value = assistant?.icon || assistant?.category || 'chat';

    const colorInput = document.getElementById('llma-asst-color');
    if (colorInput) colorInput.value = assistant?.color || colorInput.defaultValue;

    // Avatar preview
    const preview = document.getElementById('llma-avatar-preview');
    if (preview) {
        delete preview.dataset.avatarData;
        if (assistant?.avatar) {
            preview.innerHTML = `<img src="${llmaEscapeHtml(assistant.avatar)}" alt="${llmaEscapeHtml(translate('Avatar'))}">`;
            preview.dataset.avatarData = assistant.avatar;
        } else {
            preview.innerHTML = '';
            preview.style.background = llmaGradientBg(assistant?.color);
            preview.textContent = llmaCategoryIcon(assistant?.icon || assistant?.category || 'chat');
        }
    }

    // Instructions: parse into editing state. Each instruction can be a plain string (legacy)
    // or { default, variants[] } (new shape with per-model overrides).
    LLMAState._editingInstructions = llmaParseInstructionsForEditor(assistant?.instructions);
    llmaActiveInstrTab = 'chat';
    llmaRenderInstructionTab('chat');
    document.getElementById('llma-instr-mode').value = 'chat';
    editor.querySelectorAll('details').forEach(section => section.open = false);
    const sheet = document.getElementById('llma-character-sheet');
    for (const field of sheet.querySelectorAll('[data-character-field]')) {
        field.value = assistant?.characterSheet?.[field.dataset.characterField] || '';
    }
    sheet.open = starter === 'character' || Object.keys(assistant?.characterSheet || {}).length > 0;
    const starterHint = document.getElementById('llma-profile-starter-hint');
    const hints = {
        personal: 'Uses your saved preferences when relevant. Tool access starts off.',
        coding: 'Switch to Code in chat to select a workspace and use coding tools.',
        character: 'Roleplay is on. Personal memory extraction and tools start off. Story continuity stays with the chat.'
    };
    starterHint.hidden = !hints[starter];
    starterHint.textContent = hints[starter] ? translate(hints[starter]) : '';
    document.getElementById('llma-instr-test-panel').style.display = 'none';
    document.getElementById('llma-instr-test-input').value = '';

    // Extends dropdown — list every other assistant the user can see as a possible parent
    llmaPopulateExtendsDropdown(assistant);

    // Parameters
    llmaSetEl('llma-asst-temperature', assistant?.parameters?.temperature ?? '');
    llmaSetEl('llma-asst-max-tokens',  assistant?.parameters?.maxTokens ?? '');
    llmaSetEl('llma-asst-top-p',       assistant?.parameters?.topP ?? '');

    // Per-assistant opt-out of the chat-model prompt style (Settings > Prompt styles). Defaults to on.
    // Only written on save when this assistant already had its own value or the user changed the box, so editing something else never overrides what a parent says.
    LLMAState._editingPromptAddendumOwn = typeof assistant?.promptAddendum === 'boolean';
    LLMAState._editingPromptAddendumTouched = false;
    const promptAddendumBox = document.getElementById('llma-asst-prompt-addendum');
    if (promptAddendumBox) {
        promptAddendumBox.checked = LLMAState._editingPromptAddendumOwn ? assistant.promptAddendum : true;
    }
    llmaRefreshPromptAddendumBox();

    // This assistant's switch for rewriting image prompts. "Default" stores nothing of its own, so a parent's value (or the settings) applies.
    const autoEnhanceSelect = document.getElementById('llma-asst-auto-enhance');
    if (autoEnhanceSelect) {
        autoEnhanceSelect.value = typeof assistant?.autoEnhance === 'boolean' ? (assistant.autoEnhance ? 'on' : 'off') : 'default';
        autoEnhanceSelect.onchange = llmaRefreshAutoEnhanceHint;
    }
    llmaRefreshAutoEnhanceHint();

    // Per-assistant opt-out of the automatic memory extractor. Defaults to on; written on save only when this assistant already had its own value or the box was changed.
    LLMAState._editingMemoryExtractionOwn = typeof assistant?.memoryExtraction === 'boolean';
    LLMAState._editingMemoryExtractionTouched = false;
    const memoryExtractionBox = document.getElementById('llma-asst-memory-extraction');
    if (memoryExtractionBox) {
        memoryExtractionBox.checked = LLMAState._editingMemoryExtractionOwn ? assistant.memoryExtraction : assistant?._effectiveMemoryExtraction !== false;
    }

    LLMAState._editingRoleplayOwn = typeof assistant?.roleplay === 'boolean';
    LLMAState._editingRoleplayTouched = false;
    LLMAState._editingRoleplayClear = false;
    const roleplayBox = document.getElementById('llma-asst-roleplay');
    if (roleplayBox) {
        roleplayBox.checked = LLMAState._editingRoleplayOwn ? assistant.roleplay : assistant?._effectiveRoleplay === true;
    }

    llmaRefreshRoleplayBox();

    // Master tool-calling switch (separate from which tools are checked below — this is whether ANY
    // tool system prompt is injected at all). Defaults to on for new/unset assistants.
    const toolsEnabledBox = document.getElementById('llma-asst-tools-enabled');
    if (toolsEnabledBox) {
        toolsEnabledBox.checked = assistant?.toolsEnabled !== false;
        llmaUpdateAssistantToolsChecklistState(toolsEnabledBox.checked);
    }

    // Prefill from the resolved effective set; the save only writes an explicit list if one existed
    // or the user touches a checkbox (see llmaSaveAssistantFromEditor).
    LLMAState._editingHadOwnToolList = Array.isArray(assistant?.enabledToolIds);
    LLMAState._editingToolsTouched = false;
    llmaRenderAssistantToolsChecklist(assistant?._effectiveToolIds || assistant?.enabledToolIds || []);
    // The tool renderer preserves live input when toggling tools, but a new editor starts fresh.
    document.getElementById('llma-asst-tool-config')?.replaceChildren();
    llmaRenderAssistantToolConfig(assistant);
    llmaAssistantEditorSession = { baseline: JSON.stringify(llmaAssistantPayload()) };
    llmaInstructions.refreshSource();
    editor.scrollIntoView({ block: 'start' });
}

// Greys out (but doesn't clear) the per-tool checklist when the master switch is off, so it's visually
// clear the individual checkboxes don't matter until tool calling is turned back on for this assistant.
function llmaUpdateAssistantToolsChecklistState(enabled) {
    const container = document.getElementById('llma-assist-tools');
    if (container) container.classList.toggle('llma-tools-master-off', !enabled);
}

// Normalizes any instruction value into the editing-state shape.
// Accepts plain string (legacy), { default, variants[] } (new shape), or null/undefined.
function llmaParseInstructionsForEditor(rawInstructions) {
    const out = {};
    const src = rawInstructions || {};
    for (const key of LLMA_INSTRUCTION_KEYS) {
        const node = src[key];
        if (typeof node === 'string') {
            out[key] = { default: node, variants: [] };
        } else if (node && typeof node === 'object') {
            out[key] = {
                default: typeof node.default === 'string' ? node.default : '',
                variants: Array.isArray(node.variants) ? node.variants.map(v => ({
                    matchKind: v.matchKind || 'glob',
                    match:     v.match || '',
                    text:      v.text || ''
                })) : []
            };
        } else {
            out[key] = { default: '', variants: [] };
        }
    }
    return out;
}

// Shows what the parent assistant says about the chat-model prompt style when this assistant has no value of its own, and keeps the box in step with the chosen parent until the user touches it.
function llmaRefreshPromptAddendumBox() {
    const box = document.getElementById('llma-asst-prompt-addendum');
    const hint = document.getElementById('llma-asst-prompt-addendum-hint');
    if (!box) return;
    if (LLMAState._editingPromptAddendumOwn || LLMAState._editingPromptAddendumTouched) {
        if (hint) hint.textContent = '';
        return;
    }
    const parent = LLMAState.assistants.find(a => a.id === (document.getElementById('llma-asst-extends')?.value || ''));
    const inherited = parent ? parent._effectivePromptAddendum !== false : true;
    box.checked = inherited;
    if (hint) hint.textContent = parent ? `${translate('Inherited from')} ${parent.name}: ${inherited ? translate('on') : translate('off')}` : '';
}

// Keep inherited roleplay mode in step with the selected parent until the user sets an override.
function llmaRefreshRoleplayBox() {
    const box = document.getElementById('llma-asst-roleplay');
    if (!box) return;
    const inherit = document.getElementById('llma-asst-roleplay-inherit');
    const override = LLMAState._editingRoleplayOwn || LLMAState._editingRoleplayTouched;
    if (inherit) inherit.hidden = !override;
    if (override) return;
    const parent = LLMAState.assistants.find(a => a.id === (document.getElementById('llma-asst-extends')?.value || ''));
    box.checked = parent?._effectiveRoleplay === true;
}

// Says what the parent assistant's auto-enhance switch is when this assistant is left on "Default".
function llmaRefreshAutoEnhanceHint() {
    const select = document.getElementById('llma-asst-auto-enhance');
    const hint = document.getElementById('llma-asst-auto-enhance-hint');
    if (!select || !hint) return;
    const parent = LLMAState.assistants.find(a => a.id === (document.getElementById('llma-asst-extends')?.value || ''));
    const inherited = parent?._effectiveAutoEnhance;
    hint.textContent = select.value === 'default' && typeof inherited === 'boolean'
        ? `${translate('Inherited from')} ${parent.name}: ${inherited ? translate('on') : translate('off')}` : '';
}

// Populates the "Extends" dropdown with every assistant except the one being edited
// (preventing self-parenting). Cycles further down the chain are caught by the resolver.
function llmaPopulateExtendsDropdown(assistant) {
    const sel = document.getElementById('llma-asst-extends');
    if (!sel) return;
    const current = assistant?.extends || '';
    sel.innerHTML = `<option value="">${translate('(no parent — standalone)')}</option>`;
    for (const a of LLMAState.assistants) {
        if (assistant && a.id === assistant.id) continue;
        const opt = document.createElement('option');
        opt.value = a.id;
        opt.textContent = a.name + (a._scope === 'shared' ? ' (shared)' : '');
        if (a.id === current) opt.selected = true;
        sel.appendChild(opt);
    }
}

/** Read the same assistant fields for previews and saves. */
function llmaReadAssistantDraft(name) {
    // Sync the currently-visible instruction tab into the editing state, then serialize all tabs.
    llmaSyncCurrentInstructionTabToState();
    const extendsId = document.getElementById('llma-asst-extends')?.value?.trim() || '';

    const assistant = {
        id:          llmaEditingAsstId || null,
        name:        name,
        description: document.getElementById('llma-asst-desc')?.value?.trim() || '',
        icon:        document.getElementById('llma-asst-category')?.value || 'chat',
        color:       document.getElementById('llma-asst-color')?.value || '',
        instructions: llmaSerializeInstructionsForSave(),
        parameters:   {},
    };
    if (extendsId) assistant.extends = extendsId;

    const sheet = {};
    for (const field of document.querySelectorAll('#llma-character-sheet [data-character-field]')) {
        const text = field.value.trim();
        if (text) {
            sheet[field.dataset.characterField] = text;
        }
    }
    assistant.characterSheet = Object.keys(sheet).length ? sheet : null;

    const temp = document.getElementById('llma-asst-temperature');
    const maxTok = document.getElementById('llma-asst-max-tokens');
    const topP = document.getElementById('llma-asst-top-p');
    if (temp?.value) assistant.parameters.temperature = parseFloat(temp.value);
    if (maxTok?.value) assistant.parameters.maxTokens = parseInt(maxTok.value, 10);
    if (topP?.value) assistant.parameters.topP = parseFloat(topP.value);

    assistant.toolsEnabled = document.getElementById('llma-asst-tools-enabled')?.checked !== false;
    if (LLMAState._editingPromptAddendumOwn || LLMAState._editingPromptAddendumTouched) {
        assistant.promptAddendum = document.getElementById('llma-asst-prompt-addendum')?.checked !== false;
    }
    if (LLMAState._editingMemoryExtractionOwn || LLMAState._editingMemoryExtractionTouched) {
        assistant.memoryExtraction = document.getElementById('llma-asst-memory-extraction')?.checked !== false;
    }
    if (LLMAState._editingRoleplayOwn || LLMAState._editingRoleplayTouched) {
        assistant.roleplay = document.getElementById('llma-asst-roleplay')?.checked === true;
    } else if (LLMAState._editingRoleplayClear) {
        assistant.roleplay = null;
    }
    // null clears this assistant's own switch (an omitted field would leave the saved one in place).
    const autoEnhance = document.getElementById('llma-asst-auto-enhance')?.value;
    if (autoEnhance) {
        assistant.autoEnhance = autoEnhance === 'default' ? null : autoEnhance === 'on';
    }
    // Omitted list = inherit from parent; only send when explicit or touched.
    if (LLMAState._editingHadOwnToolList || LLMAState._editingToolsTouched) {
        assistant.enabledToolIds = llmaReadAssistantEnabledToolIds();
    }
    const toolConfig = llmaSerializeAssistantToolConfig();
    if (toolConfig) assistant.toolConfig = toolConfig;

    return assistant;
}

async function llmaSaveAssistantFromEditor() {
    let session = llmaAssistantEditorSession;
    if (!session || session.saving) return;
    let payload = llmaAssistantPayload();
    let assistant = payload.assistant;
    if (!assistant.name) { llmaShowToast('Name is required', 'error'); return; }
    if (session.upload) {
        llmaShowToast('Wait for the avatar preview to finish.', 'warning');
        return;
    }

    let submitted = JSON.stringify(payload);
    session.saving = true;
    try {
        // The upload endpoint replaces the file at its storage key. Never write to the
        // current avatar's key, even if saving the assistant fails after the upload.
        let avatar = session.avatarDraft;
        if (avatar) {
            if (!avatar.url) {
                let result = await llmaRequest('LLMAssistantUploadAssistantAvatar', {
                    assistantId: avatar.key, imageData: avatar.data
                });
                if (!result?.success || !result.url) {
                    llmaShowToast(result?.error || 'Avatar upload failed', 'error');
                    return;
                }
                avatar.url = result.url;
            }
            if (session !== llmaAssistantEditorSession || !llmaAsstEditorIsOpen()) return;
            assistant.avatar = avatar.url;
        }
        const result = await llmaRequest('LLMAssistantSaveAssistant', payload);
        if (result && result.success === false) {
            llmaShowToast(result.error || 'Failed to save assistant', 'error');
            return;
        }
        // A slow save must not close another assistant or discard edits made after clicking Save.
        if (llmaAssistantEditorSession === session) {
            session.baseline = submitted;
            if (!llmaAssistantEditorDirty()) {
                llmaCancelAssistantEditor();
            }
        }
        await llmaLoadAssistants();
        llmaRenderAssistantList();
        llmaRenderWelcomeAssistants();
        if (llmaChatAssistantId() === assistant.id) llmaRenderAssistantPanel(assistant.id);
        llmaShowToast('Assistant saved', 'success');
    } catch (ex) {
        llmaShowToast('Failed to save assistant', 'error');
    }
    finally {
        session.saving = false;
    }
}

async function llmaDeleteAssistant(id) {
    if (!id) return;
    let session = llmaAssistantEditorSession;
    const assistant = LLMAState.assistants.find(a => a.id === id);
    const scope = assistant?._scope || undefined;
    const isRevert = assistant?._scope === 'personal' && assistant?._hasSharedCounterpart;
    const confirmText = isRevert
        ? translate('Revert this assistant to the shared default? Your personal customizations will be removed.')
        : translate('Delete this assistant?');
    if (!confirm(confirmText)) return;
    try {
        const result = await llmaRequest('LLMAssistantDeleteAssistant', { assistantId: id, scope });
        if (result && result.success === false) {
            llmaShowToast(result.error || 'Failed to delete assistant', 'error');
            return;
        }
        if (llmaAssistantEditorSession === session) {
            document.getElementById('llma-asst-editor').style.display = 'none';
            llmaAssistantEditorSession = null;
        }
        await llmaLoadAssistants();
        llmaRenderAssistantList();
        llmaRenderWelcomeAssistants();
        llmaShowToast(result?.reverted ? translate('Reverted to the shared version') : translate('Assistant deleted'), 'info');
    } catch {
        llmaShowToast('Failed to delete assistant', 'error');
    }
}

// -- Avatar Upload --
// Picks a file → reads as data URI for preview → uploads to the per-user OutputDirectory
// via LLMAssistantUploadAssistantAvatar → stores the returned URL on the preview's dataset.
// We upload eagerly (on file pick, not on save) so the assistant JSON never carries base64 —
// it carries a URL. The /View/{user}/{rest} route already enforces per-user auth.
function llmaSetupAvatarUpload() {
    const uploadBtn = document.getElementById('llma-avatar-upload-btn');
    const fileInput = document.getElementById('llma-avatar-file');
    if (uploadBtn && fileInput) {
        uploadBtn.addEventListener('click', () => fileInput.click());
        fileInput.addEventListener('change', async () => {
            let session = llmaAssistantEditorSession;
            if (!session || !fileInput.files?.length) return;
            let file = fileInput.files[0];
            fileInput.value = '';
            if (!['image/png', 'image/jpeg', 'image/webp', 'image/gif'].includes(file.type) || file.size > 2 * 1024 * 1024) {
                llmaShowToast('Choose a PNG, JPEG, WebP or GIF up to 2 MB.', 'error');
                return;
            }
            let upload = session.upload = { key: 'avatar-' + llmaGenerateId() };
            let current = () => llmaAssistantEditorSession === session && session.upload === upload;
            let preview = document.getElementById('llma-avatar-preview');
            try {
                let dataUrl = await llmaFileToBase64(file);
                if (!current()) return;
                // Keep the preview local to this draft. Discarding it must never change a file.
                upload.data = dataUrl;
                session.avatarDraft = upload;
                if (preview) {
                    let img = document.createElement('img');
                    img.src = dataUrl;
                    img.alt = translate('Avatar');
                    preview.replaceChildren(img);
                    preview.dataset.avatarData = upload.key;
                }
            }
            catch (ex) {
                if (current()) llmaShowToast('Could not read the avatar image.', 'error');
            }
            finally {
                if (current()) session.upload = null;
            }
        });
    }

    // Color picker updates preview
    const colorInput = document.getElementById('llma-asst-color');
    if (colorInput) {
        colorInput.addEventListener('input', () => {
            const preview = document.getElementById('llma-avatar-preview');
            if (preview && !preview.querySelector('img')) {
                preview.style.background = `linear-gradient(135deg,${colorInput.value},${llmaShiftColor(colorInput.value, -40)})`;
            }
        });
    }
}

// -- Instruction Tabs --
function llmaSetupInstrTabs() {
    document.getElementById('llma-instr-mode').addEventListener('change', e => llmaSwitchInstrTab(e.target.value));
    document.getElementById('llma-add-variant')?.addEventListener('click', () => {
        llmaSyncCurrentInstructionTabToState();
        const state = llmaGetEditingInstructionState(llmaActiveInstrTab);
        state.variants.push({ matchKind: 'glob', match: '', text: '' });
        llmaRenderInstructionVariants(llmaActiveInstrTab);
    });
    // Test button: toggles the inline preview panel; Run actually fires the LLM call.
    document.getElementById('llma-instr-test-btn')?.addEventListener('click', () => {
        const panel = document.getElementById('llma-instr-test-panel');
        if (panel) panel.style.display = panel.style.display === 'none' ? '' : 'none';
        const input = document.getElementById('llma-instr-test-input');
        if (input && panel?.style.display === '') input.focus();
    });
    document.getElementById('llma-instr-test-run')?.addEventListener('click', () => llmaInstructions.runTest());
    document.getElementById('llma-instr-test-input')?.addEventListener('keydown', (e) => {
        if (e.key === 'Enter' && !e.shiftKey) {
            e.preventDefault();
            llmaInstructions.runTest();
        }
    });
}

function llmaGetEditingInstructionState(mode) {
    LLMAState._editingInstructions = LLMAState._editingInstructions || {};
    LLMAState._editingInstructions[mode] = LLMAState._editingInstructions[mode] || { default: '', variants: [] };
    return LLMAState._editingInstructions[mode];
}

function llmaSwitchInstrTab(mode) {
    // Save the currently-edited tab into state before switching.
    llmaSyncCurrentInstructionTabToState();
    llmaActiveInstrTab = mode;
    llmaRenderInstructionTab(mode);
    llmaInstructions.refreshSource();
}

// Pulls the editor controls' current values into LLMAState._editingInstructions[currentMode].
function llmaSyncCurrentInstructionTabToState() {
    const mode = llmaActiveInstrTab;
    if (!mode) return;
    const state = llmaGetEditingInstructionState(mode);
    const area = document.getElementById('llma-instr-area');
    if (area) state.default = area.value;
    const rows = document.querySelectorAll('#llma-instr-variants .llma-variant-row');
    state.variants = Array.from(rows).map(row => ({
        matchKind: row.querySelector('.llma-variant-kind')?.value || 'glob',
        match:     (row.querySelector('.llma-variant-pattern')?.value || '').trim(),
        text:      row.querySelector('.llma-variant-text')?.value || ''
    }));
}

// Renders the editor controls from LLMAState._editingInstructions[mode].
function llmaRenderInstructionTab(mode) {
    const state = llmaGetEditingInstructionState(mode);
    const area = document.getElementById('llma-instr-area');
    if (area) area.value = state.default || '';
    llmaRenderInstructionVariants(mode);
}

function llmaRenderInstructionVariants(mode) {
    const container = document.getElementById('llma-instr-variants');
    if (!container) return;
    container.innerHTML = '';
    const state = llmaGetEditingInstructionState(mode);
    state.variants.forEach((variant, idx) => {
        const row = document.createElement('div');
        row.className = 'llma-variant-row';
        row.innerHTML = `
            <div class="llma-variant-row-head">
                <select class="llma-variant-kind translate" title="How to interpret the pattern">
                    <option value="exact" class="translate">Exact</option>
                    <option value="family" class="translate">Family</option>
                    <option value="provider" class="translate">Provider</option>
                    <option value="tag" class="translate">Tag</option>
                    <option value="glob" class="translate">Glob</option>
                </select>
                <input type="text" class="llma-variant-pattern" placeholder="claude-* | family:llama | provider:anthropic" autocomplete="off">
                <button type="button" class="llma-variant-remove translate" title="Remove variant">&times;</button>
            </div>
            <textarea class="llma-variant-text translate" rows="3" placeholder="System prompt used for this matcher (overrides Default when matched)..."></textarea>
        `;
        if (typeof applyTranslations === 'function') applyTranslations(row);
        row.querySelector('.llma-variant-kind').value = variant.matchKind || 'glob';
        row.querySelector('.llma-variant-pattern').value = variant.match || '';
        row.querySelector('.llma-variant-text').value = variant.text || '';
        row.querySelector('.llma-variant-remove').addEventListener('click', () => {
            llmaSyncCurrentInstructionTabToState();
            llmaGetEditingInstructionState(mode).variants.splice(idx, 1);
            llmaRenderInstructionVariants(mode);
            llmaInstructions.refreshSource();
        });
        container.appendChild(row);
    });
}

// Builds the assistant.instructions JSON to ship to the server.
// Empty defaults with no variants are dropped so we don't bloat the saved blob.
function llmaSerializeInstructionsForSave() {
    const out = {};
    for (const key of LLMA_INSTRUCTION_KEYS) {
        const state = llmaGetEditingInstructionState(key);
        const variants = (state.variants || [])
            .filter(v => v.match || v.text)
            .map(v => ({
                matchKind: v.matchKind || 'glob',
                match:     v.match || '',
                text:      v.text || ''
            }));
        const defaultText = state.default || '';
        if (defaultText || variants.length > 0) {
            out[key] = { default: defaultText, variants };
        }
    }
    return out;
}

// -- Keyboard Shortcuts --
// Returns true when the LLM Assistant tab is the focused part of the page. We don't have a
// reliable "is the tab active" signal from SwarmUI's tab system, so we approximate: the
// container exists, is visible, and either has focus inside it or the user isn't focused
// anywhere meaningful. Used to gate global shortcuts so they don't fire on other tabs.
function llmaIsTabActive() {
    const c = document.getElementById('llma-container');
    if (!c) return false;
    // The tab pane is hidden via display:none in SwarmUI's tab system. offsetParent is null
    // for display:none elements (and a few edge cases like position:fixed root, which we don't use).
    if (c.offsetParent === null) return false;
    return true;
}

// Modifier key that matches the user's platform — Cmd on Mac, Ctrl elsewhere. We honor both
// so cross-platform documentation can just say "Cmd/Ctrl" and either works for everyone.
function llmaModKey(e) {
    return e.ctrlKey || e.metaKey;
}

function llmaSetupKeyboardShortcuts() {
    document.addEventListener('keydown', (e) => {
        if (!llmaIsTabActive()) return;
        if (document.getElementById('llma-settings-overlay')?.style.display != 'none' && e.key != 'Escape') {
            if (llmaModKey(e) && e.key.toLowerCase() == 'k') {
                e.preventDefault();
                llmaSettingsNavigation.focusSearch();
            }
            return;
        }
        const tag = document.activeElement?.tagName;
        const inEditable = tag === 'INPUT' || tag === 'TEXTAREA' || document.activeElement?.isContentEditable;

        // Cmd/Ctrl + K → focus the thread search. Works even when an input has focus elsewhere
        // (matches the slash-command-bar convention from VS Code / Slack / GitHub).
        if (llmaModKey(e) && (e.key === 'k' || e.key === 'K') && !e.shiftKey && !e.altKey) {
            const search = document.getElementById('llma-thread-search');
            if (search) {
                e.preventDefault();
                search.focus();
                search.select();
                return;
            }
        }

        // Cmd/Ctrl + Shift + F → open the in-thread find bar (browser's Cmd+F stays untouched).
        if (llmaModKey(e) && e.shiftKey && (e.key === 'F' || e.key === 'f')) {
            if (LLMAState.activeThreadId && typeof llmaOpenFindBar === 'function') {
                e.preventDefault();
                llmaOpenFindBar();
                return;
            }
        }

        // Cmd/Ctrl + N → new thread with the active assistant. Skip when typing so users can still
        // type the letter 'n' in messages with Ctrl held for browser shortcuts they expect.
        if (llmaModKey(e) && (e.key === 'n' || e.key === 'N') && !e.shiftKey && !e.altKey) {
            if (inEditable) return;
            e.preventDefault();
            if (LLMAState.activeAssistantId && LLMAState.assistants.some(a => a.id === LLMAState.activeAssistantId)) {
                llmaStartChatWithAssistant(LLMAState.activeAssistantId, { persist: false });
            } else {
                llmaShowWelcome();
            }
            return;
        }

        // Up/Down arrows in the thread list move the highlighted item and (on Enter) switch threads.
        // Only intercepted while focus is on a thread row — otherwise arrows are free for textareas.
        if ((e.key === 'ArrowUp' || e.key === 'ArrowDown') && document.activeElement?.classList?.contains('llma-thread-name')) {
            e.preventDefault();
            const items = Array.from(document.querySelectorAll('#llma-thread-list button.llma-thread-name'));
            const idx = items.indexOf(document.activeElement);
            const next = e.key === 'ArrowDown' ? Math.min(items.length - 1, idx + 1) : Math.max(0, idx - 1);
            items[next]?.focus();
            return;
        }

        if (e.key === 'Escape') {
            llmaCloseAllPopovers();
            if (llmaInstructions.isOpen()) {
                llmaInstructions.close();
                return;
            }
            if (llmaRewriteControls.previewOpen()) {
                llmaRewriteControls.closePreview();
                return;
            }
            const assetOverlay = document.getElementById('llma-asset-overlay');
            if (assetOverlay && assetOverlay.style.display !== 'none') {
                if (typeof llmaCloseAssetViewer === 'function') llmaCloseAssetViewer();
                return;
            }
            if (document.getElementById('llma-settings-overlay')?.style.display !== 'none') {
                llmaSettingsNavigation.back();
            }
        }
    });
}

// -- Responsive Layout --
function llmaSetupResponsive() {
    const check = () => {
        const w = window.innerWidth;
        const toggle = document.getElementById('llma-asst-toggle');
        if (toggle) toggle.style.display = ''; // always reachable: the panel now starts collapsed on wide screens too
    };
    check();
    window.addEventListener('resize', llmaDebounce(check, 120));
}

// -- Popover Management --
function llmaCloseAllPopovers(except) {
    const popovers = ['llma-params-popover', 'llma-export-menu'];
    for (const id of popovers) {
        const el = document.getElementById(id);
        if (el && el !== except) el.style.display = 'none';
    }
    if (except?.id !== 'llma-thinking-popover') llmaThinking.close();
    const enhance = document.getElementById('llma-enhance-popover');
    if (enhance && enhance !== except) llmaRewriteControls.closePopover();
    // The model menu is a class-toggled popover (not display:none), so close it separately.
    llmaCloseModelMenu();
    document.querySelectorAll('.llma-icon-btn.active').forEach(b => b.classList.remove('active'));
}

// -- Prompt Buttons (Generate Tab) --
let llmaPromptButtonsInjected = false;

function llmaSetupPromptButtons() {
    if (llmaPromptButtonsInjected) return;
    const promptBox = document.getElementById('alt_prompt_textbox');
    if (!promptBox) return;
    if (document.getElementById('llma-enhance-prompt-btn')) { llmaPromptButtonsInjected = true; return; }

    const parent = promptBox.closest('.prompt-area, .prompt_box_area, .input-group') || promptBox.parentElement;
    if (!parent) return;

    const btnRow = document.createElement('div');
    btnRow.className = 'llma-prompt-btn-row';

    const enhanceBtn = document.createElement('button');
    enhanceBtn.id = 'llma-enhance-prompt-btn';
    enhanceBtn.className = 'basic-button';
    enhanceBtn.textContent = translate('Enhance Prompt');
    enhanceBtn.addEventListener('click', async () => {
        const current = promptBox.value?.trim();
        if (!current) return;
        enhanceBtn.disabled = true;
        enhanceBtn.textContent = translate('Enhancing...');
        try {
            // With an image model selected, rewrite for that model (its style, format and tag handling); with none, or when no style applies, fall back to the general enhance.
            const imageModel = document.getElementById('input_model')?.value || '';
            const negBox = document.getElementById('input_negativeprompt');
            const rewrite = imageModel ? await llmaRequest('LLMAssistantRewritePrompt', { prompt: current, imageModel: imageModel, negative: negBox?.value || '', fresh: true }) : null;
            if (rewrite?.success && rewrite.style && !rewrite.rewritten) {
                // A style applies but nothing was rewritten (the model failed, or the prompt was already right): leave the text and say why.
                llmaShowToast(rewrite.warnings?.[0] || rewrite.skipped || 'The prompt was left as written.', 'info');
            }
            else if (rewrite?.success && rewrite.style) {
                promptBox.value = rewrite.text;
                if (typeof triggerChangeFor === 'function') { triggerChangeFor(promptBox); }
                if (negBox && rewrite.negative != negBox.value) {
                    negBox.value = rewrite.negative;
                    if (typeof triggerChangeFor === 'function') { triggerChangeFor(negBox); }
                }
                if (rewrite.warnings?.length) { llmaShowToast(rewrite.warnings[0], 'info'); }
            }
            else {
                const resp = await llmaRequest('LLMAssistantSendMessage', { message: current, instructionId: 'prompt' });
                if (resp.response) { promptBox.value = resp.response; if (typeof triggerChangeFor === 'function') triggerChangeFor(promptBox); }
            }
        } catch { llmaShowToast('Enhance failed', 'error'); }
        finally { enhanceBtn.disabled = false; enhanceBtn.textContent = translate('Enhance Prompt'); }
    });

    const randomBtn = document.createElement('button');
    randomBtn.id = 'llma-random-prompt-btn';
    randomBtn.className = 'basic-button';
    randomBtn.textContent = translate('Random Prompt');
    randomBtn.addEventListener('click', async () => {
        randomBtn.disabled = true;
        randomBtn.textContent = translate('Generating...');
        try {
            const resp = await llmaRequest('LLMAssistantSendMessage', { message: 'Generate a random prompt.', instructionId: 'randomprompt' });
            if (resp.response) { promptBox.value = resp.response; if (typeof triggerChangeFor === 'function') triggerChangeFor(promptBox); }
        } catch { llmaShowToast('Random prompt failed', 'error'); }
        finally { randomBtn.disabled = false; randomBtn.textContent = translate('Random Prompt'); }
    });

    btnRow.appendChild(enhanceBtn);
    btnRow.appendChild(randomBtn);
    parent.appendChild(btnRow);
    llmaPromptButtonsInjected = true;
}

// -- Auto-boot -- gated on sessionReadyCallbacks; booting earlier races getSession() (401 on first call).
(function llmaAttachBoot() {
    let started = false;
    function start() {
        if (started) return;
        if (document.getElementById('llma-container')) {
            started = true;
            llmaInit();
            return;
        }
        const obs = new MutationObserver(() => {
            if (document.getElementById('llma-container')) {
                obs.disconnect();
                started = true;
                llmaInit();
            }
        });
        obs.observe(document.body, { childList: true, subtree: true });
    }
    function tryAttach() {
        if (typeof sessionReadyCallbacks !== 'undefined' && Array.isArray(sessionReadyCallbacks)) {
            sessionReadyCallbacks.push(start);
            return true;
        }
        return false;
    }
    if (tryAttach()) return;
    let tries = 0;
    const iv = setInterval(() => {
        if (tryAttach() || ++tries > 50) {
            clearInterval(iv);
            if (tries > 50) {
                console.warn('[LLMAssistant] sessionReadyCallbacks never appeared; booting without it.');
                start();
            }
        }
    }, 100);
})();

// Also try to inject prompt buttons when DOM changes
const llmaPromptObs = new MutationObserver(() => {
    if (!llmaPromptButtonsInjected) llmaSetupPromptButtons();
    if (llmaPromptButtonsInjected) llmaPromptObs.disconnect();
});
llmaPromptObs.observe(document.body, { childList: true, subtree: true });
