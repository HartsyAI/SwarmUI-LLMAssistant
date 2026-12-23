/* ================================================================
   LLM Assistant - chat/chat-render.js
   Message DOM rendering, history rebuild, scroll, and in-bubble status.
   ================================================================ */

(function () {
    'use strict';

    /** Compact, distinct reasons why this reply did not receive earlier messages. */
    function llmaHistoryOmissionLabels(meta) {
        let parts = [];
        if (meta?.messageLimitOmitted > 0) parts.push(translate(meta.messageLimitOmitted == 1 ? '1 earlier message omitted by message limit' : '{0} earlier messages omitted by message limit').replace('{0}', meta.messageLimitOmitted));
        if (meta?.windowOmitted > 0) parts.push(translate(meta.windowOmitted == 1 ? '1 earlier message omitted to fit context window' : '{0} earlier messages omitted to fit context window').replace('{0}', meta.windowOmitted));
        return parts;
    }

    /** Explain why a turn ended without running the last tool call. */
    function llmaRoundLimitLabel(meta) {
        return meta?.truncated && meta?.reason == 'max_iterations'
            ? translate('Stopped at the tool round limit; the last tool call was not run') : '';
    }

    /** Render a full message list into the thread container (used on thread load/switch). */
    function llmaRenderMessageHistory(messages, keepScroll = false) {
        const container = document.getElementById('llma-messages');
        if (!container) return;
        // With keepScroll, a reader who has scrolled away from the end stays there.
        const heldTop = keepScroll && !llmaIsAtBottom(container) ? container.scrollTop : null;
        const restoreFocus = llmaA11y.rememberMessageFocus();
        container.innerHTML = '';
        // Compare groups: a user turn with 2+ sibling replies (shared groupId) renders as side-by-side
        // columns instead of the single active reply. We render the columns once at the user message and
        // skip the group's siblings when they show up later on the active path.
        const skip = new Set();
        for (const msg of messages) {
            if (skip.has(msg.id)) continue;
            // Prefer the persisted media entries (server-authoritative: url + mediaType) over a legacy/in-memory
            // base64 image; <img src> handles both transparently.
            const media = (Array.isArray(msg.media) && msg.media.length > 0) ? msg.media : (msg.imageBase64 || null);
            if (msg.kind == 'session_report') {
                // A report from a session that finished, put in the chat for the model to read: shown as a note, not as something the user typed.
                const note = document.createElement('div');
                note.className = 'llma-session-update alert alert-secondary py-2 px-3 my-2 small text-break';
                note.dataset.msgId = msg.id;
                note.textContent = msg.content || '';
                container.appendChild(note);
                continue;
            }
            llmaAppendMessageToDOM(msg.role, msg.content, media, msg.id, msg.meta, msg.documents);
            if (msg.role === 'assistant' && Array.isArray(msg.toolCalls) && msg.toolCalls.length > 0) {
                let bubble = document.querySelector(`[data-msg-id="${CSS.escape(msg.id)}"] .llma-msg-bubble`);
                if (bubble) {
                    llmaReplayReply(bubble, msg);
                }
            }
            if (msg.role === 'user' && typeof llmaCompareSiblings === 'function') {
                const sibs = llmaCompareSiblings(msg.id);
                if (sibs.length >= 2) {
                    if (typeof llmaRenderCompareGroupHistory === 'function') llmaRenderCompareGroupHistory(msg.id);
                    sibs.forEach(s => skip.add(s.id));
                }
            }
        }
        llmaRebuildAssetsForThread();
        // Files waiting in the composer belong to the chat they were attached in.
        llmaChatDocuments.renderPending();
        // Retry, or the way to the rest of a branch that stops short.
        llmaActions.syncTail();
        // Where a long chat's start was replaced by a summary.
        llmaContext.renderMarker();
        // Tokens and cost under each reply, from the figures already fetched; fresh ones follow.
        llmaUsage.render();
        llmaUsage.scheduleRefresh();
        // Refresh the empty-chat greeting: it shows when the rendered list is empty and hides otherwise.
        if (typeof llmaRenderEmptyChatGreeting === 'function') {
            llmaRenderEmptyChatGreeting();
        }
        // Loading/switching a thread always lands at the latest message with follow re-enabled.
        LLMAState._autoFollow = heldTop === null;
        llmaToggleScrollButton(heldTop !== null);
        llmaScrollToBottom();
        restoreFocus();
        if (heldTop !== null) {
            container.scrollTo({ top: heldTop, behavior: 'instant' });
        }
    }

    /**
     * Build the branch indicator for a message that has sibling branches (created by editing a user
     * message or regenerating an assistant reply): a labeled pill — ⑂ ‹ Branch k / n › ▾ — where the
     * chevrons step and the label opens a picker listing every branch with a preview + time so you can
     * jump straight to one. Returns null when the message has no siblings.
     */
    function llmaBuildBranchPager(nodeId) {
        if (typeof llmaSiblingsOf !== 'function') return null;
        const node = (LLMAState.allNodes || []).find(n => n.id === nodeId);
        if (!node || node.unsaved) return null;
        const sibs = llmaSiblingsOf(node);
        if (!sibs || sibs.length < 2) return null;
        const idx = sibs.findIndex(n => n.id === nodeId);

        const pager = document.createElement('div');
        pager.className = 'llma-branch-pager';

        const pill = document.createElement('div');
        pill.className = 'llma-branch-pill';

        const icon = document.createElement('span');
        icon.className = 'llma-branch-icon';
        icon.textContent = '⑂'; // branch glyph
        icon.setAttribute('aria-hidden', 'true');

        const prev = document.createElement('button');
        prev.className = 'llma-branch-nav';
        prev.type = 'button';
        prev.textContent = '‹';
        prev.title = translate('Previous branch');
        prev.setAttribute('aria-label', prev.title);
        prev.disabled = idx <= 0;
        prev.addEventListener('click', (e) => { e.stopPropagation(); llmaSwitchBranch(nodeId, -1); });

        const label = document.createElement('button');
        label.className = 'llma-branch-label';
        label.type = 'button';
        label.title = translate('Show all branches');
        label.setAttribute('aria-haspopup', 'dialog');
        label.setAttribute('aria-expanded', 'false');
        label.innerHTML = `${translate('Branch')} ${idx + 1} <span class="llma-branch-sep">/</span> ${sibs.length} <span class="llma-branch-caret">▾</span>`;

        const next = document.createElement('button');
        next.className = 'llma-branch-nav';
        next.type = 'button';
        next.textContent = '›';
        next.title = translate('Next branch');
        next.setAttribute('aria-label', next.title);
        next.disabled = idx >= sibs.length - 1;
        next.addEventListener('click', (e) => { e.stopPropagation(); llmaSwitchBranch(nodeId, +1); });

        pill.append(icon, prev, label, next);
        pager.appendChild(pill);

        // The picker dropdown is built lazily on open so its previews reflect current state.
        label.addEventListener('click', (e) => {
            e.stopPropagation();
            const existing = pager.querySelector('.llma-branch-menu');
            if (existing) {
                existing.remove();
                label.setAttribute('aria-expanded', 'false');
                return;
            }
            // A click made with Enter or Space reports no click count: focus then moves into the list.
            llmaOpenBranchMenu(pager, sibs, nodeId, label, e.detail === 0);
        });

        return pager;
    }

    /** Open the branch-picker dropdown under `pager`, one row per sibling branch. `trigger` is the button that opened it. */
    function llmaOpenBranchMenu(pager, sibs, activeId, trigger, byKeyboard) {
        // Close any other open branch menus first.
        document.querySelectorAll('.llma-branch-menu').forEach(m => m.remove());

        const menu = document.createElement('div');
        menu.className = 'llma-branch-menu';
        menu.setAttribute('role', 'dialog');
        menu.setAttribute('aria-label', translate('Branches'));
        menu.addEventListener('keydown', e => llmaA11y.moveWithArrows(e, Array.from(menu.children)));
        sibs.forEach((sib, i) => {
            const row = document.createElement('button');
            row.type = 'button';
            row.className = 'llma-branch-menu-row' + (sib.id === activeId ? ' active' : '');
            if (sib.id === activeId) {
                row.setAttribute('aria-current', 'true');
            }

            const num = document.createElement('span');
            num.className = 'llma-branch-menu-num';
            num.textContent = `${i + 1}`;

            const text = document.createElement('span');
            text.className = 'llma-branch-menu-text';
            const raw = (sib.content || '').replace(/\s+/g, ' ').trim();
            text.textContent = raw ? (raw.length > 60 ? raw.slice(0, 60) + '…' : raw) : translate('(empty)');

            const time = document.createElement('span');
            time.className = 'llma-branch-menu-time';
            time.textContent = (sib.timestamp && typeof llmaRelativeTime === 'function') ? llmaRelativeTime(sib.timestamp) : '';

            row.append(num, text, time);
            row.addEventListener('click', (e) => {
                e.stopPropagation();
                const hadFocus = menu.contains(document.activeElement);
                menu.remove();
                trigger.setAttribute('aria-expanded', 'false');
                if (hadFocus) {
                    trigger.focus();
                }
                if (sib.id !== activeId) llmaSwitchToBranch(sib.id);
            });
            menu.appendChild(row);
        });
        pager.appendChild(menu);
        trigger.setAttribute('aria-expanded', 'true');
        if (byKeyboard) {
            (menu.querySelector('.active') || menu.firstElementChild)?.focus();
        }

        // Dismiss on outside click / Escape (bound on the next tick so this very click doesn't close it).
        setTimeout(() => {
            const onAway = (ev) => {
                if (!menu.contains(ev.target)) { cleanup(); }
            };
            const onKey = (ev) => {
                if (ev.key !== 'Escape' || !menu.isConnected) {
                    return;
                }
                ev.preventDefault();
                ev.stopPropagation();
                cleanup();
                trigger.focus();
            };
            const cleanup = () => {
                menu.remove();
                trigger.setAttribute('aria-expanded', 'false');
                document.removeEventListener('mousedown', onAway, true);
                document.removeEventListener('keydown', onKey, true);
            };
            document.addEventListener('mousedown', onAway, true);
            document.addEventListener('keydown', onKey, true);
        }, 0);
    }

    /**
     * Build the element for one attached media entry: <video controls> when its mediaType is video/* (or, for a bare
     * URL string with no type, its extension is a video one), <img> otherwise. File-private.
     */
    function llmaBuildMediaElement(entry) {
        const url = typeof entry === 'string' ? entry : entry?.url;
        if (!url) return null;
        const type = typeof entry === 'string' ? '' : (entry.mediaType || '');
        const isVideo = type.startsWith('video/') || (!type && /^data:video\/|\.(mp4|m4v|webm|mov)(\?|#|$)/i.test(url));
        const el = document.createElement(isVideo ? 'video' : 'img');
        if (isVideo) {
            el.controls = true;
            el.preload = 'metadata';
            el.playsInline = true;
        }
        el.src = url;
        el.className = 'llma-msg-image';
        el.setAttribute(isVideo ? 'aria-label' : 'alt', translate(isVideo ? 'Attached video' : 'Attached image'));
        return el;
    }

    /** Append a single message row (Claude-style: user right-aligned pill, assistant header+body).
     *  `media` is an image URL/base64 string, one `{url, mediaType}` entry, or an array of entries (images and videos). `documents` are a user message's document references. */
    function llmaAppendMessageToDOM(role, content, media, msgId, meta, documents) {
        const container = document.getElementById('llma-messages');
        if (!container) return null;

        // First message of the thread: hide the empty-chat greeting since the
        // CSS empty-state selectors only check the messages list (not state).
        const greet = document.getElementById('llma-empty-greeting');
        if (greet && greet.style.display !== 'none') {
            greet.style.display = 'none';
            greet.innerHTML = '';
        }

        const id = msgId || llmaGenerateId();
        const isUser = role === 'user';
        const assistant = LLMAState.assistants.find(a => a.id === LLMAState.activeAssistantId);

        // Message row — column layout; user right-aligned, assistant left-aligned
        const row = document.createElement('div');
        row.className = `llma-msg-row ${isUser ? 'user' : 'assistant'}`;
        row.setAttribute('data-msg-id', id);

        if (isUser) {
            // ── User: right-aligned pill, no avatar ──
            const bubble = document.createElement('div');
            bubble.className = 'llma-msg-bubble user-bubble';
            for (const entry of (Array.isArray(media) ? media : [media])) {
                const el = llmaBuildMediaElement(entry);
                if (el) bubble.appendChild(el);
            }
            if (content) bubble.appendChild(document.createTextNode(content));
            llmaChatDocuments.showInBubble(bubble, documents);

            const actions = llmaActions.buildBar(id, 'user');

            row.appendChild(bubble);
            row.appendChild(actions);
            // Pager sits outside .llma-msg-actions so it stays visible (not hover-faded) — it's the
            // signal that this point has multiple branches.
            const userPager = llmaBuildBranchPager(id);
            if (userPager) row.appendChild(userPager);
        } else {
            // ── Assistant: header (avatar + name) → body (content + meta + actions) ──
            const header = document.createElement('div');
            header.className = 'llma-msg-header';

            const avatar = document.createElement('div');
            avatar.className = 'llma-msg-avatar ai-avatar';
            if (assistant?.avatar) {
                const img = document.createElement('img');
                // The name is written beside it.
                img.alt = '';
                img.src = assistant.avatar;
                avatar.appendChild(img);
            } else {
                avatar.style.background = assistant?.color || 'var(--emphasis)';
                avatar.textContent = llmaCategoryIcon(assistant?.icon || assistant?.category || 'chat');
            }
            const sender = document.createElement('span');
            sender.className = 'llma-msg-sender';
            sender.textContent = assistant?.name || translate('Assistant');
            header.appendChild(avatar);
            header.appendChild(sender);

            const body = document.createElement('div');
            body.className = 'llma-msg-body';

            const bubble = document.createElement('div');
            bubble.className = 'llma-msg-bubble ai-bubble';
            if (content) {
                bubble.innerHTML = llmaRenderAssistantContent(content, id);
                llmaPostRenderMermaid(bubble);
            } else if (!(meta && (meta.error || meta.truncated))) {
                bubble.innerHTML = '<div class="llma-typing"><span></span><span></span><span></span></div>';
            }

            const metaDiv = document.createElement('div');
            metaDiv.className = 'llma-msg-meta';
            if (meta) {
                const parts = [];
                if (meta.model) parts.push(meta.model);
                if (meta.genTime != null) parts.push(`${meta.genTime}s`);
                if (meta.stopReason === 'length') {
                    parts.push(translate('cut off (max tokens)'));
                    metaDiv.classList.add('llma-msg-meta-truncated');
                }
                if (llmaRoundLimitLabel(meta)) parts.push(llmaRoundLimitLabel(meta));
                parts.push(...llmaHistoryOmissionLabels(meta));
                metaDiv.textContent = parts.join(' · ');
            }

            const actions = llmaActions.buildBar(id, 'assistant');

            body.appendChild(bubble);
            // A reply that failed keeps its text, and the message goes under it.
            if (meta && meta.error) bubble.insertAdjacentHTML('afterend', llmaErrorBlockHtml(meta.error));
            body.appendChild(metaDiv);
            body.appendChild(actions);
            // Pager outside the hover-faded actions so it stays visible as a branch indicator.
            const aiPager = llmaBuildBranchPager(id);
            if (aiPager) body.appendChild(aiPager);
            row.appendChild(header);
            row.appendChild(body);
        }

        container.appendChild(row);
        llmaScrollToBottom();
        return id;
    }

    /**
     * Scroll the message container to the latest message — but only when auto-follow is active, so a
     * user reading earlier text mid-stream isn't yanked back down. Pass force=true to scroll
     * unconditionally (eg the user just sent a message or switched threads).
     */
    function llmaScrollToBottom(force) {
        const container = document.getElementById('llma-messages');
        if (!container) return;
        if (!force && LLMAState._autoFollow === false) return;
        container.scrollTop = container.scrollHeight;
    }

    /** True when the viewport is at (or within `threshold`px of) the bottom of the message list. */
    function llmaIsAtBottom(container, threshold = 64) {
        return container.scrollHeight - container.scrollTop - container.clientHeight <= threshold;
    }

    /** Show/hide the floating "scroll to latest" button. */
    function llmaToggleScrollButton(show) {
        document.getElementById('llma-scroll-bottom-btn')?.classList.toggle('visible', !!show);
    }

    /** Re-enable auto-follow and snap to the bottom (button click / new user message). */
    function llmaResumeAutoFollow() {
        LLMAState._autoFollow = true;
        llmaToggleScrollButton(false);
        llmaScrollToBottom(true);
    }

    /**
     * Wire the smart-scroll behavior on the message container (idempotent). Auto-follow stays on while
     * the user is at the bottom; scrolling UP turns it off and reveals the scroll-to-latest button;
     * returning to the bottom (manually or via the button) turns it back on. Direction-based so the
     * smooth programmatic scroll-to-bottom can't momentarily flip the state and cause flicker.
     */
    function llmaSetupScroll() {
        const container = document.getElementById('llma-messages');
        if (!container || container.dataset.llmaScrollBound === '1') return;
        container.dataset.llmaScrollBound = '1';
        if (LLMAState._autoFollow === undefined) LLMAState._autoFollow = true;
        let lastTop = container.scrollTop;
        container.addEventListener('scroll', () => {
            const top = container.scrollTop;
            const goingUp = top < lastTop - 2;
            lastTop = top;
            const atBottom = llmaIsAtBottom(container);
            if (atBottom) {
                LLMAState._autoFollow = true;
            } else if (goingUp) {
                LLMAState._autoFollow = false;
            }
            llmaToggleScrollButton(!LLMAState._autoFollow && !atBottom);
        }, { passive: true });
        document.getElementById('llma-scroll-bottom-btn')?.addEventListener('click', llmaResumeAutoFollow);
    }

    /** The error block for a failed reply: the humanized message, its hint, and the raw detail as a tooltip. */
    function llmaErrorBlockHtml(error) {
        const info = (typeof llmaHumanizeError === 'function')
            ? llmaHumanizeError(error)
            : { title: (typeof llmaShortError === 'function' ? llmaShortError(error) : String(error)) || translate('Something went wrong'), hint: null, detail: '' };
        let body = `<div class="llma-msg-error-title">${llmaEscapeHtml(info.title)}</div>`;
        if (info.hint) body += `<div class="llma-msg-error-hint">${llmaEscapeHtml(info.hint)}</div>`;
        if (info.showDetail && info.detail != info.title) {
            body += `<div class="llma-msg-error-detail">${llmaEscapeHtml(info.detail)}</div>`;
        }
        // Keep the raw detail reachable via tooltip when it differs from the shown title.
        const tip = info.detail && info.detail !== info.title ? ` title="${llmaEscapeHtml(info.detail)}"` : '';
        return `<div class="llma-msg-error"${tip}>` +
            `<span class="llma-msg-error-icon" aria-hidden="true">⚠</span>` +
            `<div class="llma-msg-error-body">${body}</div>` +
        `</div>`;
    }

    /** Replaces the bubble with an error block, for a reply that showed no text. */
    function llmaShowErrorInBubble(bubble, error) {
        if (!bubble) return;
        console.error('[LLMAssistant] chat error:', error);
        bubble.innerHTML = llmaErrorBlockHtml(error);
    }

    /** Adds an error block right after the bubble, under the text it shows, so a partial reply stays on screen. */
    function llmaAppendErrorToBubble(bubble, error) {
        if (!bubble) return;
        console.error('[LLMAssistant] chat error:', error);
        bubble.insertAdjacentHTML('afterend', llmaErrorBlockHtml(error));
    }

    /**
     * Replace (or clear) a bubble's typing indicator with a labeled spinner. Used for slow backend
     * startup events — most importantly local model loads which can take 10+ seconds on a cold start.
     * Passing label=null clears the indicator (called once the first real chunk arrives).
     */
    function llmaShowLoadStatusInBubble(bubble, label) {
        if (!bubble) return;
        let banner = bubble.querySelector('.llma-load-status');
        if (label === null || label === undefined) {
            banner?.remove();
            return;
        }
        if (!banner) {
            // Hide the typing dots while the status banner is up; we re-insert dots once load finishes.
            const typing = bubble.querySelector('.llma-typing');
            if (typing) typing.style.display = 'none';
            banner = document.createElement('div');
            banner.className = 'llma-load-status';
            banner.innerHTML = '<span class="llma-spinner" aria-hidden="true"></span><span class="llma-load-status-text"></span>';
            bubble.insertBefore(banner, bubble.firstChild);
        }
        const text = banner.querySelector('.llma-load-status-text');
        if (text) text.textContent = label;
    }

    // --- Public API (called by sibling files + other chat/ modules) ---
    window.llmaRenderMessageHistory   = llmaRenderMessageHistory;
    window.llmaHistoryOmissionLabels  = llmaHistoryOmissionLabels;
    window.llmaRoundLimitLabel = llmaRoundLimitLabel;
    window.llmaAppendMessageToDOM     = llmaAppendMessageToDOM;
    window.llmaScrollToBottom         = llmaScrollToBottom;
    window.llmaResumeAutoFollow       = llmaResumeAutoFollow;
    window.llmaToggleScrollButton     = llmaToggleScrollButton;
    window.llmaSetupScroll            = llmaSetupScroll;
    window.llmaShowErrorInBubble      = llmaShowErrorInBubble;
    window.llmaAppendErrorToBubble    = llmaAppendErrorToBubble;
    window.llmaErrorBlockHtml         = llmaErrorBlockHtml;
    window.llmaShowLoadStatusInBubble = llmaShowLoadStatusInBubble;
})();
