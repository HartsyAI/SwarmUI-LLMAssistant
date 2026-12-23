/* ================================================================
   LLM Assistant - chat/chat-composer.js
   Input-area wiring (send/stop/attach/drop/paste + "/" picker hooks),
   char count, and the message actions that change the chat (edit / delete / regenerate).
   ================================================================ */

(function () {
    'use strict';

    /** Wire up the composer: send/stop buttons, textarea autoresize, attach/drop, paste. */
    function llmaSetupInput() {
        const input   = document.getElementById('llma-input');
        const sendBtn = document.getElementById('llma-send-btn');
        const stopBtn = document.getElementById('llma-stop-btn');

        if (sendBtn) sendBtn.addEventListener('click', () => llmaSendMessage());
        if (stopBtn) stopBtn.addEventListener('click', () => llmaStopGeneration());

        // "/" tools button — opens the same picker as typing "/", as a full menu of the assistant's tools.
        const toolsBtn = document.getElementById('llma-tools-btn');
        if (toolsBtn) toolsBtn.addEventListener('click', () => {
            if (typeof llmaPickerOpenAll === 'function') llmaPickerOpenAll();
        });

        // Tools on/off toggle for the active chat — see tool-picker.js's llmaToggleThreadTools().
        const toolsToggleBtn = document.getElementById('llma-tools-toggle-btn');
        if (toolsToggleBtn) toolsToggleBtn.addEventListener('click', () => {
            if (typeof llmaToggleThreadTools === 'function') llmaToggleThreadTools();
        });
        if (typeof llmaUpdateToolsToggleBtn === 'function') llmaUpdateToolsToggleBtn();

        // Thinking toggle: cycles auto → on → off; llmaBuildPayload sends the matching enableThinking with every request.
        const thinkingBtn = document.getElementById('llma-thinking-toggle-btn');
        LLMAState.thinkingMode = llmaLoadThinkingMode();
        if (thinkingBtn) thinkingBtn.addEventListener('click', () => {
            LLMAState.thinkingMode = llmaNextThinkingMode(LLMAState.thinkingMode);
            llmaSaveThinkingMode(LLMAState.thinkingMode);
            llmaUpdateThinkingToggleBtn();
        });
        llmaUpdateThinkingToggleBtn();

        // Approval mode (Ask / Auto / Plan): a request carries it, and the chat remembers it.
        for (const radio of document.querySelectorAll('input[name="llma-approval"]')) {
            radio.addEventListener('change', () => {
                if (radio.checked) {
                    llmaSetApprovalMode(radio.value, true);
                }
            });
        }
        llmaUpdateApprovalControl();

        if (input) {
            input.addEventListener('keydown', e => {
                // Let the "/" tool picker consume navigation/select/close keys first (plain Enter falls through).
                if (typeof llmaPickerOnKeydown === 'function' && llmaPickerOnKeydown(e)) return;
                if (e.key !== 'Enter' || e.shiftKey) return;
                // Ctrl/Cmd+Enter always sends, regardless of the Enter-to-Send setting.
                if (e.ctrlKey || e.metaKey) {
                    e.preventDefault();
                    llmaSendMessage();
                    return;
                }
                if (LLMAState.enterToSend && !e.altKey) {
                    e.preventDefault();
                    llmaSendMessage();
                }
            });
            input.addEventListener('input', () => {
                input.style.height = 'auto';
                input.style.height = Math.min(input.scrollHeight, 140) + 'px';
                llmaUpdateCharCount(input.value);
                if (typeof llmaPickerOnInput === 'function') llmaPickerOnInput(input);
            });
            input.addEventListener('paste', e => llmaHandlePaste(e));
        }

        // File attach. The label opens a file picker via the hidden input. Documents work with every model; an image or video the model can't take is refused by llmaHandleAttach.
        const attachFile = document.getElementById('llma-attach-file');
        if (attachFile) {
            attachFile.addEventListener('change', () => llmaAttachFiles([...(attachFile.files || [])]));
        }

        // Drag & drop on input area, through the same gate as the paperclip.
        const inputArea = document.querySelector('.llma-input-wrap');
        if (inputArea) {
            inputArea.addEventListener('dragover', e => { e.preventDefault(); inputArea.style.borderColor = 'var(--emphasis)'; });
            inputArea.addEventListener('dragleave', () => { inputArea.style.borderColor = ''; });
            inputArea.addEventListener('drop', e => {
                e.preventDefault();
                inputArea.style.borderColor = '';
                llmaAttachFiles([...(e.dataTransfer?.files || [])]);
            });
        }
    }

    /** Attaches chosen or dropped files: every document, and the first image or video (a message carries one). File-private. */
    function llmaAttachFiles(files) {
        let pictured = false;
        for (let file of files) {
            let picture = ['image', 'video'].includes(llmaAttachKind(file));
            if (!picture || !pictured) {
                llmaHandleAttach(file);
            }
            pictured = pictured || picture;
        }
    }

    /** Shows the Thinking mode on the composer button: its label, title, aria-pressed and the on/off class. */
    function llmaUpdateThinkingToggleBtn() {
        const btn = document.getElementById('llma-thinking-toggle-btn');
        if (!btn) return;
        const mode = LLMAState.thinkingMode;
        const label = btn.querySelector('.llma-thinking-toggle-label');
        if (label) label.textContent = mode === 'on' ? translate('On') : mode === 'off' ? translate('Off') : translate('Auto');
        btn.classList.toggle('on', mode === 'on');
        btn.classList.toggle('off', mode === 'off');
        btn.setAttribute('aria-pressed', mode === 'auto' ? 'mixed' : String(mode === 'on'));
        // title is reassigned every time this runs — translate() directly, never class="translate".
        btn.title = mode === 'on'
            ? translate('Thinking is ON: the model reasons before answering. Click for OFF.')
            : mode === 'off'
                ? translate('Thinking is OFF: the model answers directly. Click for Auto.')
                : translate("Thinking is Auto: the model's own default applies. Click for ON.");
    }

    /** Update the "~N tokens" char-count hint under the input. */
    function llmaUpdateCharCount(text) {
        const counter = document.getElementById('llma-char-count');
        if (!counter) return;
        if (!text || text.length === 0) { counter.textContent = ''; return; }
        counter.textContent = `~${Math.ceil(text.length / 4)} ${translate('tokens')}`;
    }

    /** Copy a message's plain text to the clipboard (Copy as Markdown is in chat-actions.js). */
    function llmaCopyMessage(msgId) {
        const node = llmaActions.node(msgId);
        if (node) {
            llmaActions.copy(llmaActions.plainTextOf(node));
        }
    }

    /** Delete a message and everything under it (optimistic local removal; re-fetch on server rejection). Asks first when that takes other messages with it. */
    async function llmaDeleteMessage(msgId) {
        if (!LLMAState.activeThreadId || !msgId || llmaActions.deleting) return;
        if (llmaActions.refuseIfBusy('Stop generation before deleting messages')) return;
        const release = llmaLeafCoordinator.acquire(LLMAState.activeThreadId);
        if (!release) return;
        llmaActions.deleting = true;
        try {
            await llmaDeleteFromServer(msgId);
        }
        finally {
            llmaActions.deleting = false;
            release();
        }
    }

    /** What a delete says when the stored chat does not hold the message: nothing was deleted by it. */
    const LLMA_NOT_SAVED = 'That message was not in the saved chat';

    /** Reads the chat as stored, asks if need be, and deletes. File-private. */
    async function llmaDeleteFromServer(msgId) {
        const threadId = LLMAState.activeThreadId;
        // A delete made from the keyboard leaves focus on the message that took this one's place.
        const row = document.querySelector(`#llma-messages [data-msg-id="${msgId}"]`);
        const focusAt = row?.contains(document.activeElement) ? llmaA11y.messageRows().indexOf(row) : -1;
        // The stored chat decides what the delete takes with it, and whether the message was saved at all: the page's own idea of both can be behind.
        let saved;
        try {
            saved = await llmaActions.fetchThread(threadId);
        }
        catch (error) {
            console.error('[LLMAssistant] Could not read the chat before a delete:', error);
            llmaShowToast('Failed to delete message', 'error');
            return;
        }
        if (LLMAState.activeThreadId !== threadId || llmaActions.busy()) return;
        // A reply whose connection dropped may still be being written, as this message or under it.
        const writing = llmaActions.stillWriting(msgId, saved);
        if (!writing.length && !saved.messages.some(m => m.id === msgId)) {
            // Never saved (a reply that failed or was stopped before anything), or already gone: show the chat as it is stored.
            llmaShowStoredThread(saved, focusAt, LLMA_NOT_SAVED);
            return;
        }
        // Asked before anything is stopped, so saying no changes nothing.
        const below = llmaActions.countBelow(msgId, saved.messages.concat(writing));
        if (below > 0 && !confirm(llmaActions.deleteQuestion(below))) return;
        if (writing.length) {
            let stopped;
            try {
                ({ thread: saved, stopped } = await llmaActions.stopWriting(threadId, writing));
            }
            catch (error) {
                console.error('[LLMAssistant] Could not stop a reply before a delete:', error);
                llmaShowToast('Failed to delete message', 'error');
                return;
            }
            if (LLMAState.activeThreadId !== threadId || llmaActions.busy()) return;
            if (!saved.messages.some(m => m.id === msgId)) {
                llmaShowStoredThread(saved, focusAt, stopped ? 'The reply was stopped before it was saved' : LLMA_NOT_SAVED);
                return;
            }
        }
        // Optimistic local removal so the UI feels snappy; if the server rejects we re-fetch to recover.
        const prevMessages = LLMAState.messages;
        LLMAState.messages = prevMessages.filter(m => m.id !== msgId);
        const el = document.querySelector(`[data-msg-id="${msgId}"]`);
        if (el) el.remove();
        llmaRebuildAssetsForThread();
        llmaUpdateContextBar();
        try {
            const res = await llmaRequest('LLMAssistantDeleteMessage', { threadId: threadId, messageId: msgId });
            if (LLMAState.activeThreadId !== threadId) return;
            if (!res?.success) {
                llmaShowToast(res?.error || 'Failed to delete message', 'error');
                await llmaReloadActiveThread();
                return;
            }
            // Adopt the authoritative thread: in the branch model a delete removes the whole subtree
            // beneath the message and may move the active leaf, so re-render from the server's view.
            if (res.thread) {
                llmaShowStoredThread(typeof res.thread === 'string' ? JSON.parse(res.thread) : res.thread, focusAt);
            }
        } catch {
            if (LLMAState.activeThreadId !== threadId) return;
            llmaShowToast('Failed to delete message', 'error');
            await llmaReloadActiveThread();
            return;
        }
        // Sidebar metadata refresh (title may have changed if first message was deleted, etc.)
        llmaSaveActiveThread();
    }

    /** Draws the chat as stored after a delete, says what happened, and puts keyboard focus where the deleted message was. File-private. */
    function llmaShowStoredThread(thread, focusAt, said = 'Message deleted') {
        llmaIngestThread(thread);
        llmaRenderMessageHistory(LLMAState.messages);
        llmaRebuildAssetsForThread();
        llmaUpdateContextBar();
        llmaA11y.announce(translate(said));
        if (focusAt >= 0) {
            llmaA11y.focusMessageAt(focusAt);
        }
    }

    /** Sets how this chat approves tool calls ('ask', 'auto' or 'plan'), updates the control, and saves it on the chat when asked to. */
    function llmaSetApprovalMode(mode, persist) {
        if (!['ask', 'auto', 'plan'].includes(mode)) {
            mode = 'auto';
        }
        LLMAState.approvalMode = mode;
        llmaUpdateApprovalControl();
        if (persist && LLMAState.activeThreadId) {
            llmaRequest('LLMAssistantSetThreadApprovalMode', { threadId: LLMAState.activeThreadId, mode: mode }).catch(() => {
                llmaShowToast(translate('Could not save the approval mode for this chat'), 'error');
            });
        }
    }

    /** Shows the current approval mode in the Ask / Auto / Plan control. */
    function llmaUpdateApprovalControl() {
        const radio = document.getElementById(`llma-approval-${LLMAState.approvalMode}`);
        if (radio) {
            radio.checked = true;
        }
        llmaUpdateToolApprovalAvailability();
    }

    /** A model whose backend says it cannot call tools cannot use Auto or Plan with tools offered: those choices are greyed out with
     * a tooltip, the chat drops to Ask, and a banner says why. The server applies the same rule to every turn (see ApprovalPolicy.ForModel). */
    /** Whether this chat offers the model any tools: the assistant's tools while tool calling is on, the code tools in a code chat, or a skill. This is the
     * client's view of the server's rule (see TurnSetupService), so the choices are only greyed where the server would really run Ask. */
    function llmaToolsOfferedHere() {
        // Code tools come with a code chat unless the chat itself pins tool calling off, whatever the assistant's switch says (see CodeModeService.BringsCodeTools).
        const pinnedOff = typeof LLMAState.activeThreadToolsEnabled === 'boolean' && !LLMAState.activeThreadToolsEnabled;
        if (!pinnedOff && typeof llmaCodeMode !== 'undefined' && llmaCodeMode.canUse && llmaCodeMode.isCode) return true;
        if (typeof llmaEffectiveToolsEnabled !== 'function' || !llmaEffectiveToolsEnabled()) return false;
        if (typeof llmaPickerTools === 'function' && llmaPickerTools().length > 0) return true;
        return typeof llmaPromptAssets !== 'undefined' && llmaPromptAssets.pickerItems().some(i => i.kind === 'skill');
    }

    function llmaUpdateToolApprovalAvailability() {
        const model = (LLMAState.availableModels || []).find(m => m.id === LLMAState.currentModel);
        // A chat that offers no tools runs Ask, Auto or Plan alike, so there is nothing to grey out.
        const noTools = model?.supports_tools === false && llmaToolsOfferedHere();
        for (const mode of ['auto', 'plan']) {
            const input = document.getElementById(`llma-approval-${mode}`);
            const label = document.querySelector(`label[for="llma-approval-${mode}"]`);
            if (input) {
                input.disabled = noTools;
            }
            if (label) {
                if (!label.dataset.baseTitle) {
                    label.dataset.baseTitle = label.title;
                }
                label.classList.toggle('llma-approval-unavailable', noTools);
                label.title = noTools ? translate('This model cannot call tools, so only Ask is available for it') : label.dataset.baseTitle;
            }
        }
        const banner = document.getElementById('llma-tools-banner');
        if (banner) {
            banner.hidden = !noTools;
            banner.textContent = noTools ? translate('{model} cannot call tools. Auto and Plan are not available for it, so this chat runs in Ask.').replace('{model}', model.name || model.id) : '';
        }
        if (noTools && LLMAState.approvalMode !== 'ask') {
            llmaSetApprovalMode('ask', false);
        }
    }

    /** Edit a message in place and send it again as a new branch. */
    function llmaStartEdit(msgId) {
        if (llmaActions.refuseIfBusy('Stop generation before editing messages')) return;
        const msg = LLMAState.messages.find(m => m.id === msgId);
        if (!msg) return;
        const bubble = document.querySelector(`[data-msg-id="${msgId}"] .llma-msg-bubble`);
        if (!bubble) return;
        if (bubble.querySelector('textarea')) {
            bubble.querySelector('textarea').focus();
            return;
        }
        const original = msg.content;
        // What the bubble shows now (text and attachments), put back as it was on Cancel.
        const shown = Array.from(bubble.childNodes);
        // Match the textarea's height to the rendered bubble's current height — `rows` alone only
        // accounts for explicit newlines, not wrapped lines, so a long single-line message would
        // otherwise collapse to a tiny 2-row box the moment you click Edit.
        const originalHeight = bubble.getBoundingClientRect().height;
        bubble.innerHTML = '';

        const textarea = document.createElement('textarea');
        textarea.className = 'llma-input';
        textarea.setAttribute('aria-label', translate('Edit message'));
        textarea.value = original;
        textarea.rows = Math.max(2, original.split('\n').length);
        textarea.style.width = '100%';
        textarea.style.minHeight = `${Math.max(40, originalHeight)}px`;

        const btnRow = document.createElement('div');
        btnRow.className = 'llma-msg-edit-actions';
        const saveBtn = document.createElement('button');
        saveBtn.type = 'button';
        saveBtn.className = 'basic-button';
        saveBtn.textContent = translate('Save & resend');
        saveBtn.addEventListener('click', () => {
            const newContent = textarea.value.trim();
            if (!newContent || !LLMAState.activeThreadId) return;
            if (llmaActions.refuseIfBusy('Stop generation before editing messages')) return;
            if (llmaLeafCoordinator.refuse(LLMAState.activeThreadId)) return;
            // Edit = fork a NEW branch from this message and re-send. The original message and the replies
            // beneath it are preserved as a sibling branch, switchable via the ‹ k/n › pager. The server
            // creates the authoritative branch (LLMAssistantEditMessageWS); we mirror it locally first so
            // the messages below the edit point visibly drop away and streaming starts immediately.
            const original = (LLMAState.allNodes || []).find(m => m.id === msgId)
                || LLMAState.messages.find(m => m.id === msgId);
            const newUserId = llmaGenerateId();
            const branchNode = {
                id: newUserId, role: 'user', content: newContent,
                parentId: original ? (original.parentId ?? null) : null,
                media: original?.media,
                documents: original?.documents,
                timestamp: new Date().toISOString(),
                editedFrom: msgId,
            };
            const previousLeaf = LLMAState.activeLeafId;
            (LLMAState.allNodes = LLMAState.allNodes || []).push(branchNode);
            LLMAState.activeLeafId = newUserId;
            LLMAState.messages = llmaComputeActivePath(LLMAState.allNodes, newUserId);
            llmaRenderMessageHistory(LLMAState.messages);

            const payload = llmaBuildPayload(newContent, 'chat');
            payload.messageId = msgId;          // the message being edited (server branches from it)
            payload.content = newContent;
            payload.userMessageId = newUserId;  // store the new branch node under this id
            if (branchNode.media) payload.media = branchNode.media;
            const wording = textarea.value;
            const refused = error => llmaTakeBackEdit({ threadId: payload.threadId, messageId: msgId, branchId: newUserId, leafId: previousLeaf, wording }, error);
            llmaStreamResponse(payload, null, { endpoint: 'LLMAssistantEditMessageWS', refused });
        });
        const cancelBtn = document.createElement('button');
        cancelBtn.type = 'button';
        cancelBtn.className = 'basic-button';
        cancelBtn.textContent = translate('Cancel');
        const cancel = () => {
            bubble.replaceChildren(...shown);
            const row = bubble.closest('.llma-msg-row');
            row?.querySelector('.llma-msg-actions button[aria-label="' + translate('Edit') + '"]')?.focus();
        };
        cancelBtn.addEventListener('click', cancel);
        textarea.addEventListener('keydown', e => {
            if (e.key === 'Escape') {
                e.preventDefault();
                e.stopPropagation();
                cancel();
            }
            else if (e.key === 'Enter' && (e.ctrlKey || e.metaKey)) {
                e.preventDefault();
                saveBtn.click();
            }
        });

        btnRow.appendChild(saveBtn);
        btnRow.appendChild(cancelBtn);
        bubble.appendChild(textarea);
        bubble.appendChild(btnRow);
        textarea.focus();
    }

    /** An edit the server refused made no branch: the one drawn here goes, the chat is shown as stored, and the new wording goes back into the message's editor, or into the
     *  composer when the message cannot be edited here any more. File-private. */
    async function llmaTakeBackEdit(edit, error) {
        llmaShowToast(error, 'error');
        if (LLMAState.activeThreadId !== edit.threadId) return;
        llmaDropUnstored(edit.branchId, edit.leafId);
        await llmaReloadActiveThread();
        if (LLMAState.activeThreadId !== edit.threadId) return;
        llmaStartEdit(edit.messageId);
        const editor = document.querySelector(`#llma-messages [data-msg-id="${CSS.escape(edit.messageId)}"] textarea`);
        if (editor) {
            editor.value = edit.wording;
        }
        else {
            llmaPutBackText(edit.wording);
        }
    }

    /** A regenerate or retry the server refused: the chat is shown as stored, without the reply this page had made room for. File-private. */
    async function llmaTakeBackRegenerate(threadId, error) {
        llmaShowToast(error, 'error');
        if (LLMAState.activeThreadId === threadId) {
            await llmaReloadActiveThread();
        }
    }

    /** Regenerate an assistant reply as a NEW sibling branch (the previous reply stays switchable via the
     *  ‹ k/n › pager). The server moves the branch point to the preceding turn and streams a fresh reply. */
    function llmaRegenerateMessage(msgId) {
        if (llmaActions.refuseIfBusy('Stop generation before regenerating')) return;
        if (llmaLeafCoordinator.refuse(LLMAState.activeThreadId)) return;
        const clicked = llmaActions.node(msgId);
        if (!clicked || !LLMAState.activeThreadId) return;
        // A reply the server never saved (the request failed or was stopped before any text) is asked for again from the message before it.
        const targetId = clicked.unsaved ? clicked.parentId : msgId;
        const target = llmaActions.node(targetId);
        // A user message (Retry) is answered itself; a reply is answered from the message before it.
        const replyTo = target ? (target.role === 'user' ? target.id : target.parentId) : null;
        if (!replyTo) { llmaShowToast('Nothing to regenerate from', 'info'); return; }
        LLMAState.allNodes = LLMAState.allNodes.filter(n => !n.unsaved);
        // Drop back to the turn being answered locally; the streamed reply becomes a new child of it.
        LLMAState.activeLeafId = replyTo;
        LLMAState.messages = llmaComputeActivePath(LLMAState.allNodes, replyTo);
        llmaRenderMessageHistory(LLMAState.messages);

        const payload = llmaBuildPayload('', 'chat');
        payload.messageId = targetId; // the reply to regenerate, or the user message to answer
        llmaStreamResponse(payload, null, { endpoint: 'LLMAssistantRegenerateWS', refused: error => llmaTakeBackRegenerate(payload.threadId, error) });
    }

    // --- Public API (called by sibling files + other chat/ modules) ---
    window.llmaSetupInput        = llmaSetupInput;
    window.llmaUpdateThinkingToggleBtn = llmaUpdateThinkingToggleBtn;
    window.llmaSetApprovalMode   = llmaSetApprovalMode;
    window.llmaUpdateApprovalControl = llmaUpdateApprovalControl;
    window.llmaUpdateToolApprovalAvailability = llmaUpdateToolApprovalAvailability;
    window.llmaUpdateCharCount   = llmaUpdateCharCount;
    window.llmaCopyMessage       = llmaCopyMessage;
    window.llmaDeleteMessage     = llmaDeleteMessage;
    window.llmaStartEdit         = llmaStartEdit;
    window.llmaRegenerateMessage = llmaRegenerateMessage;
})();
