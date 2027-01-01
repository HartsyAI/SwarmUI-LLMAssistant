/* ================================================================
   LLM Assistant - utils.js
   Shared state object, API helpers, rendering, and utilities.
   Loaded first before all other LLMA scripts.
   ================================================================ */

'use strict';

// -- Global State --
const LLMAState = {
    activeThreadId:    null,
    // Per-thread tool-calling override: true/false pins it regardless of the assistant's default;
    // null/undefined means "inherit the active assistant's toolsEnabled". See tool-picker.js's
    // llmaEffectiveToolsEnabled()/llmaToggleThreadTools() and the composer's Tools toggle button.
    activeThreadToolsEnabled: null,
    savingToolsForThread: null,
    // Per-thread memory opt-out: false = "don't remember this chat"; null = follow the assistant and the master switch (see memory.js).
    activeThreadMemoryExtraction: null,
    // Per-chat prompt rewrite switch: true/false, or null to follow the assistant and the settings (see rewrite-controls.js).
    activeThreadAutoEnhance: null,
    // The assistant the loaded chat belongs to, which its turns use; activeAssistantId (the selected one) can differ from it.
    activeThreadAssistantId: null,
    activeAssistantId: null,
    messages:          [],
    threads:           [],
    assistants:        [],
    settings:          {},
    threadParams:      {},
    draftParams:       null,
    currentModel:      null,
    availableModels:   [],
    // Side-by-side compare: when compareMode is on and compareModelB is set, a send fans the prompt
    // out to currentModel (lane A) and compareModelB (lane B). See chat/chat-compare.js.
    compareMode:       false,
    compareModelB:     null,
    // Per-lane device/backend override for compare mode, keyed by lane index (0/1) → backend instance id.
    // Set from the device dropdown in a column header; applied to the NEXT send. See chat/chat-compare.js.
    laneBackends:      {},
    isGenerating:      false,
    abortController:   null,
    // The pending composer attachment (the name predates video). Image: { kind: 'image', base64, mediaType, dataUrl }.
    // Video: { kind: 'video', file, mediaType, objectUrl, sizeBytes } (the file is read to a data URI only at upload time).
    attachedImage:     null,
    markdownEnabled:   true,
    enterToSend:       true,
    showTokens:        true,
    assets:            [],
    activeAssetId:     null,
    userProfile:       null,
    // Last-load error messages for each fetch the welcome gallery depends on. Null = ok.
    // Used by the welcome banner so users get actionable feedback instead of a blank gallery.
    loadErrors:        { assistants: null, models: null, tools: null },
    // True after llmaLoadModels() saw zero models with no API error. Used to render
    // a softer "no backend running" banner that's distinct from a hard load failure.
    noBackendsRunning: false,
    // The composer's Thinking toggle: 'auto' sends no enableThinking (the model's template default: on for Dory and Qwen3),
    // 'on' and 'off' send true and false. Kept per browser; see llmaThinkingRequestValue().
    thinkingMode:      'auto',
    // How tool calls are approved in this chat: 'auto' (everything runs), 'ask' (anything that changes something asks first) or 'plan'
    // (read-only). Sent with every request; saved on the chat so it survives a reload. See llmaSetApprovalMode().
    approvalMode:      'ask',
};

// -- Thinking toggle --
const LLMA_THINKING_MODES = Object.freeze(['auto', 'on', 'off']);
const LLMA_THINKING_STORAGE_KEY = 'llma.thinkingMode';

/** The enableThinking value a request carries for a mode: true, false, or undefined (field left out, template default). */
function llmaThinkingRequestValue(mode) {
    if (mode === 'on') return true;
    if (mode === 'off') return false;
    return undefined;
}

/** The saved mode, or 'auto' when nothing (or something invalid) is stored or storage is unavailable. */
function llmaLoadThinkingMode() {
    try {
        const saved = window.localStorage.getItem(LLMA_THINKING_STORAGE_KEY);
        return LLMA_THINKING_MODES.includes(saved) ? saved : 'auto';
    } catch {
        return 'auto';
    }
}

/** Remembers the mode in this browser; a blocked storage only loses the preference. */
function llmaSaveThinkingMode(mode) {
    try {
        window.localStorage.setItem(LLMA_THINKING_STORAGE_KEY, mode);
    } catch {
        // Private window or blocked site data: the toggle still works for this page.
    }
}

// -- Shared Constants --
// Centralized so every module reads from one place. Module-local timing constants
// (companion cooldowns, etc.) stay where they're used; these are the values shared
// across files or that get tweaked often.
const LLMA_CONSTANTS = Object.freeze({
    // Toast auto-dismiss duration. Long enough to read, short enough not to linger.
    TOAST_DURATION_MS:  2600,
    // Sidebar / panel width bounds; clamp ranges for the resizable split bars.
    MIN_SIDEBAR_PX:     140,
    MAX_SIDEBAR_PX:     520,
    MIN_PANEL_PX:       180,
    MAX_PANEL_PX:       560,
    SPLIT_BAR_PX:       5,
    // Settings modal focus delay: gives the overlay layout a tick to settle before grabbing focus.
    MODAL_FOCUS_DELAY_MS: 60,
    // Sidebar focus delay after starting a chat: input element needs to exist first.
    INPUT_FOCUS_DELAY_MS: 80,
});

// -- API Helper --
function llmaRequest(route, args) {
    return new Promise((resolve, reject) => {
        // Core's genericRequest is (url, data, callback, depth, errorHandle): the error handler is the fifth argument. In the fourth it would be taken for the retry depth,
        // and a failed request would raise core's own error popup and never settle, so none of the catch blocks (or llmaUserAction's toast) would ever run.
        genericRequest(route, args, resolve, 0, (err) => {
            console.error(`[LLMAssistant] API error on ${route}:`, err);
            reject(err);
        });
    });
}

// -- CDN Loader --
const LLMA_LOADED_SCRIPTS = new Set();
const LLMA_LOADED_STYLES  = new Set();

function llmaLoadScript(src) {
    if (LLMA_LOADED_SCRIPTS.has(src)) return Promise.resolve();
    return new Promise((resolve, reject) => {
        const existing = document.querySelector(`script[src="${src}"]`);
        if (existing) { LLMA_LOADED_SCRIPTS.add(src); resolve(); return; }
        const s = document.createElement('script');
        s.src = src;
        s.onload  = () => { LLMA_LOADED_SCRIPTS.add(src); resolve(); };
        s.onerror = () => reject(new Error(`Failed to load script: ${src}`));
        document.head.appendChild(s);
    });
}

function llmaLoadStyle(href) {
    if (LLMA_LOADED_STYLES.has(href)) return;
    if (document.querySelector(`link[href="${href}"]`)) { LLMA_LOADED_STYLES.add(href); return; }
    const l = document.createElement('link');
    l.rel  = 'stylesheet';
    l.href = href;
    document.head.appendChild(l);
    LLMA_LOADED_STYLES.add(href);
}

// Base path for the vendored libraries shipped with the extension. NO CDN / external network,
// these resolve from the extension's own served assets (registered in LLMAssistantExtension.OnInit).
// See Assets/vendor/FETCH.md. Do NOT reintroduce https://cdn... URLs here.
const LLMA_VENDOR_BASE = '/ExtensionFile/LLMAssistantExtension/Assets/vendor';

async function llmaLoadVendoredLibs() {
    // Core libs (required for markdown rendering)
    llmaLoadStyle(`${LLMA_VENDOR_BASE}/highlight/github-dark.min.css`);
    await Promise.all([
        llmaLoadScript(`${LLMA_VENDOR_BASE}/marked/marked.min.js`),
        llmaLoadScript(`${LLMA_VENDOR_BASE}/highlight/highlight.min.js`),
        llmaLoadScript(`${LLMA_VENDOR_BASE}/dompurify/purify.min.js`),
    ]);
    if (window.marked && window.hljs) {
        window.marked.setOptions({
            highlight: (code, lang) => {
                const language = window.hljs.getLanguage(lang) ? lang : 'plaintext';
                return window.hljs.highlight(code, { language }).value;
            },
            breaks: true,
            gfm:    true,
        });
    }
    // Enhanced libs (KaTeX + Mermaid): loaded async, non-blocking. KaTeX's CSS pulls its woff2 fonts
    // from the sibling fonts/ folder (relative to the CSS URL), which are vendored alongside it.
    llmaLoadStyle(`${LLMA_VENDOR_BASE}/katex/katex.min.css`);
    llmaLoadScript(`${LLMA_VENDOR_BASE}/katex/katex.min.js`)
        .then(() => llmaLoadScript(`${LLMA_VENDOR_BASE}/katex/auto-render.min.js`))
        .catch(() => console.warn('[LLMAssistant] KaTeX failed to load'));
    llmaLoadScript(`${LLMA_VENDOR_BASE}/mermaid/mermaid.min.js`)
        .then(() => {
            if (window.mermaid) {
                window.mermaid.initialize({
                    startOnLoad: false,
                    theme: 'dark',
                    securityLevel: 'strict',
                    fontFamily: 'inherit',
                });
            }
        })
        .catch(() => console.warn('[LLMAssistant] Mermaid failed to load'));
}

// -- Streaming render (shared by chat-pipeline.js's single stream and chat-compare.js's lanes) --

/**
 * Incrementally filters `openTag...closeTag` spans (including a still-open, unclosed span) out of a
 * streamed text feed WITHOUT ever re-scanning previously-processed text; only a small tail (shorter than
 * either tag) is carried across `feed()` calls to catch a tag split across a chunk boundary. Outside a span
 * the tail is only what could be the start of the opening tag; `finalText()` gives it back when the text ends.
 * Replaces the old per-tick `streamingText.replace(/<tool_call>[\s\S]*?(<\/tool_call>|$)/g, '')`, which
 * re-scanned the entire accumulated message on every render.
 */
function llmaMakeHiddenSpanFilter(openTag, closeTag) {
    let visible = '';
    let hidden = false;
    let buf = '';
    function feed(chunk) {
        buf += chunk;
        for (;;) {
            if (!hidden) {
                const idx = buf.indexOf(openTag);
                if (idx === -1) {
                    let held = Math.min(buf.length, openTag.length - 1);
                    while (held > 0 && !openTag.startsWith(buf.slice(buf.length - held))) {
                        held--;
                    }
                    visible += buf.slice(0, buf.length - held);
                    buf = buf.slice(buf.length - held);
                    return;
                }
                visible += buf.slice(0, idx);
                buf = buf.slice(idx + openTag.length);
                hidden = true;
            } else {
                const idx = buf.indexOf(closeTag);
                if (idx === -1) {
                    // Hidden content is never shown, so there's nothing to flush; just bound the carried
                    // tail so a huge streaming tool-call argument doesn't grow `buf` unboundedly.
                    const safeLen = Math.max(0, buf.length - (closeTag.length - 1));
                    buf = buf.slice(safeLen);
                    return;
                }
                buf = buf.slice(idx + closeTag.length);
                hidden = false;
            }
        }
    }
    return { feed, visibleText: () => visible, finalText: () => visible + (hidden ? '' : buf) };
}

/**
 * Streaming-render controller: owns the accumulated raw text for one message segment, the hidden-span
 * filter above, and a length-adaptive throttled render so long single-segment replies don't pay a fixed
 * tick rate (and full markdown reparse+sanitize cost) regardless of length.
 * @param {() => HTMLElement} getBubble - Returns the current bubble element to render into.
 */
function llmaMakeStreamRenderer(getBubble) {
    const openTag = '<tool_call>', closeTag = '</tool_call>';
    const baseIntervalMs = 60, maxIntervalMs = 250;
    let rawText = '';
    let filter = llmaMakeHiddenSpanFilter(openTag, closeTag);
    let textContainer = null;
    let lastRender = 0;
    let pending = null;
    const clearPendingRender = () => { if (pending) { clearTimeout(pending); pending = null; } };
    const ensureTextContainer = () => {
        const bubble = getBubble();
        if (!bubble) return null;
        if (!textContainer || !textContainer.isConnected) {
            textContainer = document.createElement('div');
            textContainer.className = 'llma-msg-text-segment';
            bubble.appendChild(textContainer);
        }
        return textContainer;
    };
    // ended: nothing more comes for this segment, so all of it is drawn and no reasoning block in it is still "thinking".
    let renderNow = (ended = false) => {
        const tc = ensureTextContainer();
        if (!tc) return;
        let text = ended ? filter.finalText() : filter.visibleText();
        llmaSetRenderedHtml(tc, llmaRenderMarkdown(text.trim(), { streaming: !ended }));
        lastRender = performance.now();
    };
    // Scales up (capped) as the segment grows; re-render cost (markdown parse + sanitize) grows with
    // length too, so a long reply shouldn't keep re-paying a fixed 60ms tick rate for its whole duration.
    const currentIntervalMs = () => Math.min(maxIntervalMs, Math.max(baseIntervalMs, rawText.length / 50));
    const schedule = () => {
        const interval = currentIntervalMs();
        const since = performance.now() - lastRender;
        if (since >= interval) { clearPendingRender(); renderNow(); }
        else if (!pending) { pending = setTimeout(() => { pending = null; renderNow(); }, interval - since); }
    };
    return {
        appendChunk(text) { rawText += text; filter.feed(text); schedule(); },
        // Draws the segment that is ending first, so a chunk still waiting for its render is not dropped.
        breakSegment() { if (rawText) renderNow(true); clearPendingRender(); textContainer = null; rawText = ''; filter = llmaMakeHiddenSpanFilter(openTag, closeTag); },
        cancelPendingRender: clearPendingRender,
        // Renders all the text received now, so a stream that failed or was stopped shows what it already has.
        flushRender() { clearPendingRender(); if (rawText) renderNow(true); },
        ensureTextContainer,
        getRawText: () => rawText,
    };
}

// -- Markdown Renderer --
let llmaMermaidCounter = 0;

// The hardened allowlist for HTML made from model output, wherever it is parsed. Deliberately excludes:
//   - `style`  → blocks CSS-based UI redressing / clickjacking / data-exfil via url() in model output
//   - `id`     → blocks DOM clobbering (attacker-chosen ids colliding with getElementById/globals)
//   - `foreignObject` → classic SVG sanitizer-bypass / mutation-XSS vector
// KaTeX math, Mermaid blocks, and the code "Copy" button are injected AFTER this sanitize pass,
// so dropping these does not affect their (app-generated) markup.
const LLMA_SANITIZE_CONFIG = {
    ALLOWED_TAGS: [
        'p','br','strong','em','del','code','pre','ul','ol','li',
        'h1','h2','h3','h4','h5','h6','blockquote','hr',
        'table','thead','tbody','tr','td','th','a','img',
        'span','div','svg','path','g','rect','line','circle','text',
        'polygon','polyline','ellipse','marker','defs','clipPath','use',
        'tspan',
    ],
    ALLOWED_ATTR: [
        'href','class','target','rel','src','alt','title',
        'd','fill','stroke','stroke-width','transform',
        'viewBox','xmlns','width','height','x','y','cx','cy','r',
        'rx','ry','x1','y1','x2','y2','points','marker-end',
        'text-anchor','dominant-baseline','font-size',
        'clip-path','aria-label','role','tabindex',
    ],
};

/** Parse images in an inert template before sanitizing. Never let a reply fetch an image just by rendering.
 * Generated image cards and user attachments are rendered separately from model Markdown. */
function llmaSanitizeMarkdown(source) {
    let html = window.marked.parse(source);
    if (/<img\b/i.test(html)) {
        let template = document.createElement('template');
        template.innerHTML = html;
        for (let image of template.content.querySelectorAll('img')) {
            let src = image.getAttribute('src') || '';
            let label = image.getAttribute('alt') || translate('Image');
            let url = src && URL.canParse(src, document.baseURI) ? new URL(src, document.baseURI) : null;
            if (url?.origin == location.origin && /^\/?(View|Output)\//i.test(src)) {
                continue;
            }
            if (url && ['http:', 'https:'].includes(url.protocol)) {
                let link = document.createElement('a');
                link.href = url.href;
                link.target = '_blank';
                link.rel = 'noopener noreferrer';
                link.textContent = label + ' · ' + translate('Open image on') + ' ' + url.host;
                image.replaceWith(link);
            }
            else {
                image.replaceWith(document.createTextNode(label));
            }
        }
        html = template.innerHTML;
    }
    return window.DOMPurify.sanitize(html, LLMA_SANITIZE_CONFIG);
}

/**
 * Renders model markdown to sanitized HTML, with reasoning, LaTeX and Mermaid blocks pulled out first.
 * @param {string} text - The markdown to render.
 * @param {{streaming?: boolean}} [options] - streaming: the reply is still arriving, so an unclosed reasoning block is live.
 */
function llmaRenderMarkdown(text, options) {
    let markdown = LLMAState.markdownEnabled && window.marked && window.DOMPurify;
    let processed = text;
    // Reasoning models (Qwen3, DeepSeek-R1, GLM thinking, …) wrap their chain-of-thought in <think>…</think>.
    // Pull those out into a collapsible block so the visible answer isn't buried in raw reasoning. Handles an
    // unclosed <think> mid-stream (everything after it is still "thinking" until the closing tag arrives).
    let thinkBlocks = [];
    processed = processed.replace(/<think>([\s\S]*?)<\/think>/gi, (_, inner) => {
        thinkBlocks.push({ text: inner.trim(), live: false });
        return `%%LLMA_THINK_${thinkBlocks.length - 1}%%`;
    });
    let openThink = processed.match(/<think>([\s\S]*)$/i);
    if (openThink) {
        // Only a reply still streaming is thinking; a saved one cut off mid-reasoning is plain reasoning.
        thinkBlocks.push({ text: openThink[1].trim(), live: !!(options && options.streaming) });
        processed = processed.slice(0, openThink.index) + `%%LLMA_THINK_${thinkBlocks.length - 1}%%`;
    }

    if (!markdown) {
        return llmaRestoreReasoning(llmaEscapeHtml(processed).replace(/\n/g, '<br>'), thinkBlocks, false);
    }

    // Protect LaTeX delimiters from markdown parsing
    const latexBlocks = [];
    // Block math: $$...$$
    processed = processed.replace(/\$\$([\s\S]+?)\$\$/g, (_, tex) => {
        latexBlocks.push({ tex, display: true });
        return `%%LLMA_LATEX_${latexBlocks.length - 1}%%`;
    });
    // Inline math: $...$  (not preceded/followed by space+digit pattern to avoid false positives)
    processed = processed.replace(/(?<!\$)\$(?!\$)(.+?)(?<!\$)\$(?!\$)/g, (_, tex) => {
        latexBlocks.push({ tex, display: false });
        return `%%LLMA_LATEX_${latexBlocks.length - 1}%%`;
    });

    // Extract mermaid code blocks before markdown parsing
    const mermaidBlocks = [];
    processed = processed.replace(/```mermaid\s*\n([\s\S]*?)```/g, (_, code) => {
        mermaidBlocks.push(code.trim());
        return `%%LLMA_MERMAID_${mermaidBlocks.length - 1}%%`;
    });

    const clean = llmaSanitizeMarkdown(processed);

    // Restore LaTeX placeholders
    let result = clean;
    for (let i = 0; i < latexBlocks.length; i++) {
        const { tex, display } = latexBlocks[i];
        let rendered;
        if (window.katex) {
            try {
                rendered = window.katex.renderToString(tex, {
                    displayMode: display,
                    throwOnError: false,
                    output: 'html',
                });
            } catch {
                rendered = `<code>${llmaEscapeHtml(tex)}</code>`;
            }
        } else {
            rendered = display ? `<pre><code>${llmaEscapeHtml(tex)}</code></pre>` : `<code>${llmaEscapeHtml(tex)}</code>`;
        }
        result = result.replace(`%%LLMA_LATEX_${i}%%`, () => rendered);
    }

    // Restore Mermaid placeholders
    for (let i = 0; i < mermaidBlocks.length; i++) {
        const mId = `llma-mermaid-${++llmaMermaidCounter}`;
        const placeholder = `<div class="llma-mermaid-block" id="${mId}" data-mermaid="${llmaEscapeHtml(mermaidBlocks[i])}"><pre><code>${llmaEscapeHtml(mermaidBlocks[i])}</code></pre></div>`;
        result = result.replace(
            new RegExp(`(<p>)?%%LLMA_MERMAID_${i}%%(</p>)?`),
            () => placeholder
        );
    }

    result = llmaRestoreReasoning(result, thinkBlocks, true);

    // Add copy buttons to code blocks
    // A code block scrolls sideways when its lines are long, so it takes keyboard focus.
    result = result.replace(/<pre>/g, `<pre tabindex="0"><button class="llma-copy-code-btn" type="button">${translate('Copy')}</button>`);

    return result;
}

/** Keep thinking display controls working even when Markdown is disabled. */
function llmaRestoreReasoning(result, thinkBlocks, markdown) {
    // Restore <think> reasoning blocks as one collapsed line (app-generated shell; inner model text is
    // markdown-rendered then sanitized with the same allowlist, the preview escaped). Injected after the main
    // sanitize pass, so the <details>/<summary> shell survives without widening the allowlist for model output.
    for (let i = 0; i < thinkBlocks.length; i++) {
        let think = thinkBlocks[i];
        let innerHtml = markdown ? llmaSanitizeMarkdown(think.text || '')
            : llmaEscapeHtml(think.text).replace(/\n/g, '<br>');
        let label = think.live ? translate('Thinking...') : translate('Reasoning');
        let preview = llmaEscapeHtml(llmaThinkPreview(think.text, think.live));
        let expand = think.live ? LLMAState.expandLive : LLMAState.expandDone;
        let block = `<details${expand ? ' open' : ''} class="llma-think${think.live ? ' llma-think-live' : ''}"><summary class="llma-think-summary">`
            + `<span class="llma-think-label">${label}</span><span class="llma-think-preview">${preview}</span></summary>`
            + `<div class="llma-think-body">${innerHtml}</div></details>`;
        // A replacer function, so $& or $1 in the reasoning is inserted as written rather than expanded as a pattern.
        result = result.replace(new RegExp(`(<p>)?%%LLMA_THINK_${i}%%(</p>)?`), () => block);
    }

    return result;
}

/**
 * The one line a collapsed reasoning block shows: its latest line while it is still streaming, else its first.
 * @param {string} text - The reasoning text.
 * @param {boolean} live - Whether the block is still open (streaming).
 */
function llmaThinkPreview(text, live) {
    let lines = (text || '').split('\n');
    let line = '';
    for (let i = 0; i < lines.length; i++) {
        let candidate = lines[live ? lines.length - 1 - i : i].trim();
        if (candidate.length > 0) {
            line = candidate;
            break;
        }
    }
    return line.length > 300 ? line.slice(0, 300) : line;
}

/**
 * Sets an element's rendered HTML, keeping open any reasoning blocks the user expanded.
 * Blocks are matched by position, which stays stable while one reply re-renders as it streams.
 * @param {HTMLElement} el - The element to render into.
 * @param {string} html - The rendered HTML.
 */
function llmaSetRenderedHtml(el, html) {
    let wasOpen = [];
    let before = el.querySelectorAll('.llma-think');
    for (let i = 0; i < before.length; i++) {
        wasOpen.push({ open: before[i].open, live: before[i].classList.contains('llma-think-live') });
    }
    el.innerHTML = html;
    let after = el.querySelectorAll('.llma-think');
    for (let i = 0; i < after.length && i < wasOpen.length; i++) {
        // Preserve manual choices across redraws. An automatically expanded live block follows the finished preference.
        if (!wasOpen[i].live || after[i].classList.contains('llma-think-live') || (!LLMAState.expandLive && wasOpen[i].open)) {
            after[i].open = wasOpen[i].open;
        }
    }
    // Text drawn into a reply may repeat an image its card already shows.
    if (typeof llmaHideRepeatedImages == 'function') {
        llmaHideRepeatedImages(el.closest('.llma-msg-bubble'));
    }
}

/** Call after inserting rendered HTML into the DOM to activate mermaid diagrams. */
function llmaPostRenderMermaid(containerEl) {
    if (!window.mermaid || !containerEl) return;
    const blocks = containerEl.querySelectorAll('.llma-mermaid-block[data-mermaid]');
    blocks.forEach(async (block) => {
        if (block.dataset.rendered) return;
        block.dataset.rendered = 'true';
        try {
            const { svg } = await window.mermaid.render(block.id + '-svg', block.dataset.mermaid);
            block.innerHTML = svg;
        } catch {
            // Leave the code block fallback visible
        }
    });
}

/**
 * Puts text on the clipboard. A page served over plain HTTP from another machine has no clipboard API, so the older copy command is used there and its answer checked.
 * @param {string} text - What to copy.
 * @returns {Promise<boolean>} Whether it was copied.
 */
async function llmaWriteClipboard(text) {
    try {
        if (navigator.clipboard) {
            await navigator.clipboard.writeText(text);
            return true;
        }
        let focused = document.activeElement;
        let box = document.createElement('textarea');
        box.className = 'llma-copy-render';
        box.value = text;
        document.body.appendChild(box);
        box.focus({ preventScroll: true });
        box.select();
        let copied = document.execCommand('copy');
        box.remove();
        focused?.focus({ preventScroll: true });
        return copied;
    }
    catch (error) {
        console.error('[LLMAssistant] Copy failed:', error);
        return false;
    }
}

async function llmaCopyCode(btn) {
    const code = btn.parentElement.querySelector('code');
    if (!code) return;
    if (!await llmaWriteClipboard(code.textContent || '')) {
        llmaShowToast('Could not copy to the clipboard', 'error');
        return;
    }
    const prev = btn.textContent;
    btn.textContent = translate('Copied!');
    setTimeout(() => { btn.textContent = prev; }, 1500);
}

// Delegated handler for the code-block "Copy" buttons. Registered once (CSP-clean; no inline
// onclick), works for every dynamically-inserted markdown block (chat bubbles, asset viewer, …).
document.addEventListener('click', (e) => {
    const btn = e.target.closest?.('.llma-copy-code-btn');
    if (btn) llmaCopyCode(btn);
});

// -- HTML Escape --
function llmaEscapeHtml(str) {
    if (!str) return '';
    return str.replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;')
              .replace(/"/g, '&quot;').replace(/'/g, '&#039;');
}

/** Clamp a number to the field's own limits. An empty field uses the fallback and a valid zero survives. */
function llmaReadBoundedNumber(id, fallback) {
    let field = document.getElementById(id);
    let value = field?.valueAsNumber;
    if (!Number.isFinite(value)) {
        return fallback;
    }
    let min = field.min == '' ? -Infinity : Number(field.min);
    let max = field.max == '' ? Infinity : Number(field.max);
    return Math.min(Math.max(value, min), max);
}

/** Whole-number inputs share the same range checks. */
function llmaReadBoundedInt(id, fallback = 0) {
    return Math.trunc(llmaReadBoundedNumber(id, fallback));
}

// -- ID Generation --
function llmaGenerateId() {
    return `${Date.now().toString(36)}-${Math.random().toString(36).slice(2, 9)}`;
}

// -- Model labels --
/** Resolve historical GGUF part names only through the local catalog. Exact ids (including remote ones) win. */
function llmaCanonicalModelId(id, models = LLMAState.availableModels) {
    if (typeof id != 'string' || !id || !models || models.some(m => m.id === id)) return id;
    const key = id.toLowerCase();
    return models.find(m => m.provider === 'hartsy-local' && m.gguf_parts?.some(part => part.toLowerCase() === key))?.id || id;
}

/**
 * A short, consistent label for a backend's device or placement text: "cuda:0" and "GPU cuda" both read "GPU 0". A device reached through
 * another API says which ("Vulkan GPU 0", "Metal GPU"), so it is not taken for the CUDA device of the same number. Text naming no device
 * we know is kept.
 * @param {string} device - A device key ("cuda:0", "vulkan:1", "cpu", "cloud") or the engine's placement ("GPU cuda", "Split cuda:0 + cuda:1", "Offload on cuda").
 * @returns {string} The label.
 */
function llmaDeviceLabel(device) {
    let text = (device || '').trim();
    if (text === 'auto') { return translate('Auto'); }
    // Independent slots are separate from one model split across several cards.
    if (text.includes(' / ')) { return text.split(' / ').map(llmaDeviceLabel).join(' / '); }
    // The numbers named for each API, in the order the APIs appear. A CUDA key with no number is the first card; another API's stays bare.
    let apis = new Map();
    for (let found of text.matchAll(/\b(cuda|vulkan|metal)(?::(\d+(?:\+\d+)*))?/gi)) {
        let api = found[1].toLowerCase();
        let number = found[2] || (api == 'cuda' ? '0' : '');
        apis.set(api, [...(apis.get(api) || []), ...(number ? [number] : [])]);
    }
    if (apis.size == 0) {
        return text.toLowerCase() == 'cpu' ? 'CPU' : text;
    }
    let label = Array.from(apis, ([api, numbers]) => {
        let name = api == 'cuda' ? 'GPU' : `${api.charAt(0).toUpperCase()}${api.slice(1)} GPU`;
        return numbers.length > 0 ? `${name} ${numbers.join('+')}` : name;
    }).join(' + ');
    return /offload/i.test(text) ? `${label} ${translate('offload')}` : label;
}

/** Plain text for both the native model picker and the paged search results. */
function llmaPlacementTitle(model) {
    let placed = model.metadata?.placement || '';
    // For multiple slots, each line already identifies its own device and shared memory.
    if (placed.includes(' / ') && model.metadata?.placement_reason) { return model.metadata.placement_reason; }
    // The engine already explains estimated Vulkan heap space in its placement reason.
    let why = [placed, model.metadata?.placement_reason].filter(part => part).join(': ');
    let shared = model.metadata?.shares_host_memory;
    if (placed && (shared === 'true' || shared === true)) {
        why += '\n' + translate('The GPU shares system RAM. Its allocations count toward the RAM budget.');
    }
    return why;
}

/**
 * One option of a model select: the model's name and, once the engine holds it, where it was placed. The full placement and its reason are the tooltip.
 * @param {object} model - A model as the model list gives it.
 * @returns {string} The option's HTML.
 */
function llmaModelOptionHtml(model) {
    let placed = model.metadata?.placement || '';
    let label = llmaEscapeHtml(model.name || model.id) + (placed ? ` · ${llmaEscapeHtml(llmaDeviceLabel(placed))}` : '');
    let why = llmaPlacementTitle(model);
    let title = why ? ` title="${llmaEscapeHtml(why)}"` : '';
    return `<option value="${llmaEscapeHtml(model.id)}"${title}>${label}</option>`;
}

// -- Vision capability inference --
// Best-effort, fail-open: returns true ONLY when the model is confidently vision-capable.
// Unknown models return null so the UI can keep the paperclip enabled (no regression for
// the long tail of self-hosted models we don't recognize). When the backend later exposes
// a real vision flag in LLMModelInfo.Metadata, that takes precedence.
function llmaIsVisionModel(model) {
    if (!model) return null;
    if (model.metadata && (model.metadata.vision === 'true' || model.metadata.vision === true)) return true;
    if (model.metadata && (model.metadata.vision === 'false' || model.metadata.vision === false)) return false;
    const id = (model.id || '').toLowerCase();
    const name = (model.name || '').toLowerCase();
    const family = (model.family || '').toLowerCase();
    const provider = (model.provider || '').toLowerCase();
    const hay = `${id} ${name} ${family} ${provider}`;
    // Known vision-capable families. Conservative; only well-attested ones.
    // Every Claude model Anthropic's API still serves takes images.
    if (/claude-/.test(hay)) return true;
    if (/(gpt-4o|gpt-4\.1|gpt-4-turbo|gpt-4-vision|chatgpt-4)/.test(hay)) return true;
    if (/(gemini-1\.5|gemini-2|gemini-pro-vision|gemini-flash)/.test(hay)) return true;
    if (/(llava|moondream|minicpm-v|qwen2-vl|qwen-vl|internvl|bakllava|llama-?3\.2-vision|phi-3-vision|phi-3\.5-vision|pixtral|molmo|moss-vl)/.test(hay)) return true;
    return null;
}

// -- Video capability --
// File-picker accept list for video, and the client-side size cap (mirrors MediaStorageService.MaxVideoBytes on the server).
const LLMA_VIDEO_ACCEPT = 'video/mp4,video/webm,video/quicktime';
const LLMA_MAX_VIDEO_BYTES = 64 * 1024 * 1024;

// Strict, unlike llmaIsVisionModel: only a backend that says metadata.video is true (eg a MOSS-VL model on the local
// engine) takes video. Unknown or unflagged models read as false, because a video sent to a model that cannot decode it is
// dropped or rejected rather than degrading to a still image.
function llmaIsVideoModel(model) {
    if (!model || !model.metadata) return false;
    return model.metadata.video === true || model.metadata.video === 'true';
}
window.llmaIsVideoModel = llmaIsVideoModel;

// -- Error formatting --
// Pulls a one-line human-readable string out of whatever genericRequest's error callback hands us.
// genericRequest can hand back: an Error, a string, a {message} object, or null on network failure.
function llmaShortError(err) {
    if (!err) return null;
    if (typeof err === 'string') return err;
    if (err.message) return err.message;
    if (err.error)   return err.error;
    try { return String(err); } catch { return null; }
}

/**
 * What kind of memory a failure says ran short. Only the words backends use for running out count: a message that merely names a GPU
 * ("cuda:0") or holds "oom" inside another word is not a memory failure.
 * @param {string} low - The failure's message, lower-cased.
 * @returns {?string} 'ram' (system memory), 'vram' (graphics memory), 'other' (it does not say which), or null.
 */
function llmaMemoryErrorKind(low) {
    let ranShort = /\bout of (?:\w+ )?memory\b|\bout of vram\b|outof(?:device|host)?memory|out_of_(?:\w+_)?memory|\boom\b|\bbad_alloc\b|\bcannot allocate memory\b|\ballocation failed\b|\bno placement fits\b/.test(low)
        || /\b(?:not enough|insufficient)\b[^.]{0,40}\b(?:memory|ram|vram)\b/.test(low)
        || /\b(?:failed|unable) to allocate\b.{0,60}?(?:memory|buffer|tensor|vram|\bram\b|\b[kmg]i?b\b|\bbytes\b)/.test(low);
    if (!ranShort) {
        return null;
    }
    if (/\b(?:host|system|cpu) (?:ram|memory)\b|out_of_host_memory|outofhostmemory|\bbad_alloc\b|system\.outofmemoryexception|\bcannot allocate memory\b/.test(low)) {
        return 'ram';
    }
    return /vram|cuda|cublas|vulkan|\bgpu\b|video memory|device[ _]memory|outofdevicememory|\bno placement fits\b/.test(low) ? 'vram' : 'other';
}

/** Hartsy reports KV pressure even when the model's advertised context window has room. */
function llmaKvCacheShortfall(error) {
    return /\bkv cache\b.*\bdevice has\b.*\bfree\b/i.test(error || '');
}

/** The engine can run out of working memory while reading a prompt, including a new tool result. */
function llmaPrefillShortfall(error) {
    return /\bprefill(?: on [\w:.-]+| phase| with f32 expansion)? needs [\d.,]+ [kmgt]i?b(?: of (?:host ram|[\w:.-]+))?\.\s*[\d.,]+ [kmgt]i?b available\b/i.test(error || '');
}

// Maps a raw error (server string, WS transport event, or thrown exception) to a friendly
// { title, hint, detail } triple. The goal: never show a bare opaque "WebSocket error" again,
// recognized failures get a plain-language title plus an actionable hint, while unrecognized ones
// surface the raw text as the title (so we never hide real detail). `detail` is the raw string,
// kept for a hover tooltip / console; `showDetail` also writes it in the error block.
function llmaHumanizeError(raw) {
    const text = (llmaShortError(raw) || '').toString().trim();
    const low  = text.toLowerCase();
    // Every call below passes static copy, so translate() it here. The one exception (the final
    // "unknown error" fallback, which can pass the raw dynamic error text as the title) calls
    // make() with its own already-decided title and skips this; see `makeRaw` below.
    const make = (title, hint) => ({ title: translate(title), hint: hint ? translate(hint) : hint, detail: text });
    // Same shape, but does NOT translate title; for the one case where title may be raw dynamic text.
    const makeRaw = (title, hint) => ({ title, hint: hint ? translate(hint) : hint, detail: text });

    // Empty / generic transport failures; the most common opaque case.
    if (!text || low === 'websocket error' || low.includes('generic progressevent') || low.includes('did the server crash') || low.includes('failed to send request')) {
        return make('Couldn’t reach the LLM backend',
            'The connection dropped before a reply came back. Make sure SwarmUI and at least one LLM backend are running (Server > Backends), then try again.');
    }
    // Before the checks that look for numbers such as 401 or 429, which a message full of memory sizes can hold.
    if (llmaKvCacheShortfall(low)) {
        let found = make('Not enough room for the chat’s KV cache',
            'Free GPU memory by unloading idle image models, or lower Max Tokens. In a long chat, try /compact to summarize earlier messages before retrying.');
        found.showDetail = true;
        return found;
    }
    if (llmaPrefillShortfall(low)) {
        let primary = low.split('cpu fallback')[0];
        let location = /host ram|cpu prefill/.test(primary) ? 'ram' : /cuda|vulkan|gpu/.test(primary) ? 'vram' : '';
        let found = make('Not enough memory to read this request',
            'Unload idle models or send less text. Large tool results also count. Check which tools already ran before retrying.');
        if (location) {
            let cause = location == 'ram' ? translate('Free system RAM by closing other applications.') : translate('Free GPU memory (VRAM) by unloading idle models.');
            found.hint = cause + ' ' + translate('Large tool results also count. In a long chat, summarize earlier messages before retrying.');
        }
        found.showDetail = true;
        return found;
    }
    if (/\b(?:cuda|vulkan):\d+ admission needs [\d.,]+ [kmgt]i?b/i.test(low)) {
        let found = make('Not enough GPU memory (VRAM) to load the model',
            'Wait for other GPU work to finish, unload an idle model or choose a smaller model.');
        found.showDetail = true;
        return found;
    }
    let memory = llmaMemoryErrorKind(low);
    if (memory) {
        let found = memory == 'ram'
            ? make('Not enough system memory (RAM)', 'Close other programs or unload other models to free system RAM, or pick a smaller model, then retry.')
            : memory == 'vram'
                ? make('The GPU ran out of memory (VRAM)', 'Try a smaller model, lower Max Tokens / Context in the parameters popover, or free up VRAM, then retry.')
                : make('The model ran out of memory', 'Try a smaller model, or lower Max Tokens / Context in the parameters popover, then retry.');
        // The backend says how much is missing and where: that stays on screen.
        found.showDetail = true;
        return found;
    }
    if (low.includes('no model') || low.includes('model not found') || low.includes('no such model') || low.includes('unknown model') || low.includes('model is required') || low.includes('no provider')) {
        return make('No usable model',
            'Pick a model in the chat\'s model list. If the list is empty, start an LLM backend under Server > Backends and click the refresh icon.');
    }
    if (low.includes('no llm backend') || low.includes('no backend') || low.includes('backend is running') || low.includes('not running') || low.includes('no running')) {
        return make('No LLM backend is running',
            'Add or start one under Server > Backends, then click the refresh icon next to the model dropdown.');
    }
    if (low.includes('api key') || low.includes('apikey') || low.includes('unauthorized') || low.includes('401') || low.includes('invalid key') || low.includes('authentication')) {
        return make('The backend rejected your credentials',
            'Check your API key for this provider in the User tab, then try again.');
    }
    if (low.includes('permission') || low.includes('not allowed') || low.includes('forbidden') || low.includes('403')) {
        return make('You don’t have permission for this',
            'Ask an admin to grant the relevant llm_* permission for your account.');
    }
    if (low.includes('timeout') || low.includes('timed out')) {
        return make('The request timed out',
            'The backend took too long; it may still be loading a large model. Wait a moment and try again.');
    }
    if (low.includes('rate limit') || low.includes('429') || low.includes('quota')) {
        return make('Rate limit or quota reached',
            'The provider is throttling requests. Wait a bit, or check your plan’s usage limits, then retry.');
    }
    if (low.includes('connect') || low.includes('refused') || low.includes('econnrefused') || low.includes('unreachable')) {
        return make('Couldn’t connect to the backend',
            'The model server isn’t reachable. Check the backend’s address/status under Server > Backends.');
    }
    // Unknown; surface the raw text as the title (never translate a dynamic value), no invented hint.
    return makeRaw(text || translate('Something went wrong'), null);
}

// -- User-action wrapper --
// Standardizes error handling for user-initiated UI actions (save, delete, rename, send, etc.):
// catches, surfaces a toast with the server's error message when available, logs full details
// to the console for debugging, and returns null so callers don't have to think about exceptions.
// Background polling / hover / race-recovery code should NOT use this: silent fail is correct
// for those paths since the user didn't ask for the action.
async function llmaUserAction(fn, errorPrefix = 'Action failed') {
    try {
        return await fn();
    } catch (e) {
        const detail = llmaShortError(e);
        console.error(`[LLMAssistant] ${errorPrefix}:`, e);
        llmaShowToast(detail ? `${errorPrefix}: ${detail}` : errorPrefix, 'error');
        return null;
    }
}

// -- Toast Notifications --
let llmaToastTimer = null;

function llmaShowToast(message, type = 'info') {
    const container = document.getElementById('llma-container');
    if (!container) return;
    const existing = container.querySelector('.llma-toast');
    if (existing) existing.remove();
    if (llmaToastTimer) clearTimeout(llmaToastTimer);
    const toast = document.createElement('div');
    toast.className = `llma-toast ${type}`;
    // Matches core's doNoticePopover pattern (ui_improvements.js): translate() internally so every
    // call site gets automatic translation for free. NOTE: a few call sites across the extension already
    // concatenate dynamic content (an error detail, a count, an id) into `message` before calling us,
    // translate() self-registers that combined string as a harmless no-op key rather than crashing, but
    // it does mean those specific messages aren't usefully translatable. See the i18n audit notes.
    toast.textContent = translate(message);
    container.appendChild(toast);
    // A node added with its text is not reliably read out, so the toast is also said through the live region.
    llmaA11y.announce(toast.textContent);
    llmaToastTimer = setTimeout(() => toast.remove(), LLMA_CONSTANTS.TOAST_DURATION_MS);
}

// -- Date / Time --
function llmaRelativeTime(isoString) {
    const now  = Date.now();
    const date = new Date(isoString).getTime();
    const diff = Math.floor((now - date) / 1000);
    // Reassigned repeatedly as time passes; translate() the static fragment directly at each call
    // (never class="translate", which would cache a stale pretranslated value on the first sweep).
    if (diff < 60)    return translate('just now');
    if (diff < 3600)  return `${Math.floor(diff / 60)}${translate('m ago')}`;
    if (diff < 86400) return `${Math.floor(diff / 3600)}${translate('h ago')}`;
    return new Date(isoString).toLocaleDateString(undefined, { month: 'short', day: 'numeric' });
}

function llmaGroupByDate(threads) {
    const now    = Date.now();
    const oneDay = 86400000;
    const groups = { Today: [], Yesterday: [], 'This week': [], Older: [] };
    for (const t of threads) {
        const age = now - new Date(t.updatedAt || t.createdAt).getTime();
        if (age < oneDay)           groups['Today'].push(t);
        else if (age < 2 * oneDay)  groups['Yesterday'].push(t);
        else if (age < 7 * oneDay)  groups['This week'].push(t);
        else                        groups['Older'].push(t);
    }
    return groups;
}

/** Groups threads by their assistant, groups ordered by most recent activity. `threads` is already newest-first. */
function llmaGroupByAssistant(threads) {
    const groups = {};
    const labelById = {};
    const idByLabel = {};
    for (const t of threads) {
        const a = (LLMAState.assistants || []).find(x => x.id === t.assistantId);
        const key = a ? a.id : '';
        if (!(key in labelById)) {
            // Two assistants can share a name (personal + shared): keep their chats apart.
            let label = a?.name || translate('Other');
            for (let n = 2; label in idByLabel && idByLabel[label] != key; n++) {
                label = `${a?.name || translate('Other')} (${n})`;
            }
            labelById[key] = label;
            idByLabel[label] = key;
        }
        (groups[labelById[key]] = groups[labelById[key]] || []).push(t);
    }
    return groups;
}

// -- Color Utilities --
function llmaShiftColor(hex, amount) {
    const num = parseInt(hex.replace('#', ''), 16);
    const r   = Math.max(0, Math.min(255, (num >> 16) + amount));
    const g   = Math.max(0, Math.min(255, ((num >> 8) & 0x00FF) + amount));
    const b   = Math.max(0, Math.min(255, (num & 0x0000FF) + amount));
    return `#${((r << 16) | (g << 8) | b).toString(16).padStart(6, '0')}`;
}

/** Returns a CSS gradient background string. Uses CSS vars when no custom color is set. */
function llmaGradientBg(color) {
    if (color) return `linear-gradient(135deg,${color},${llmaShiftColor(color, -40)})`;
    return 'linear-gradient(135deg, var(--emphasis), color-mix(in srgb, var(--emphasis) 70%, black))';
}

// -- Category Icons --
const LLMA_CATEGORY_ICONS = {
    chat:     '\u{1F4AC}',
    vision:   '\u{1F441}',
    prompt:   '\u2726',
    code:     '\u2328',
    creative: '\u{1F3A8}',
    analyze:  '\u{1F50D}',
    custom:   '\u2B50',
};

// `category` is legacy read-only (the editor writes `icon`).
function llmaCategoryIcon(category) {
    return LLMA_CATEGORY_ICONS[category] || '\u2726';
}

// -- Popover Click Away --
function llmaPopoverClickAway(popoverEl, triggerEl, onClose) {
    const handler = (e) => {
        if (!popoverEl.contains(e.target) && !triggerEl.contains(e.target)) {
            onClose();
            document.removeEventListener('click', handler, true);
        }
    };
    setTimeout(() => document.addEventListener('click', handler, true), 10);
    return () => document.removeEventListener('click', handler, true);
}

// -- Chat Assistant --
/** The assistant the open chat's turns and tool runs use: the chat's own, else (no chat yet) the selected one. */
function llmaChatAssistantId() {
    return (LLMAState.activeThreadId && LLMAState.activeThreadAssistantId) || LLMAState.activeAssistantId;
}

// -- Approximate Token Count --
function llmaApproxTokens(messages) {
    const totalChars = messages.reduce((sum, m) => sum + (m.content?.length || 0), 0);
    return Math.round(totalChars / 4);
}

// -- Image to Base64 --
function llmaFileToBase64(file) {
    return new Promise((resolve, reject) => {
        const reader = new FileReader();
        reader.onload  = () => resolve(reader.result);
        reader.onerror = reject;
        reader.readAsDataURL(file);
    });
}

function llmaDataUrlToBase64(dataUrl) {
    const idx = dataUrl.indexOf(',');
    return idx !== -1 ? dataUrl.slice(idx + 1) : dataUrl;
}

function llmaDataUrlMediaType(dataUrl) {
    const match = dataUrl.match(/^data:([^;]+);/);
    return match ? match[1] : 'image/jpeg';
}

// -- Debounce --
function llmaDebounce(fn, delay) {
    let timer;
    return (...args) => {
        clearTimeout(timer);
        timer = setTimeout(() => fn(...args), delay);
    };
}

// -- Download Helper --
function llmaDownloadFile(filename, content, mimeType) {
    const blob = new Blob([content], { type: mimeType });
    const url  = URL.createObjectURL(blob);
    const a    = document.createElement('a');
    a.href     = url;
    a.download = filename;
    a.click();
    URL.revokeObjectURL(url);
}

// -- Default Settings --
const LLMA_DEFAULT_SETTINGS = {
    // Server-canonical key is "parameters" (see C# SettingsService.DefaultSettings); it must match, or the
    // General-tab defaults silently don't apply to requests.
    parameters: {
        temperature:        1.0,
        maxTokens:          4096,
        topP:               0.9,
        seed:               -1,
        maxContextMessages: 0,
        // Recurrent-block passes for a looped model (Dory); 0 = the backend's default.
        loops:              0,
        imageMaxDimension:  1536,
        // Attached documents (see chat-documents.js; the server holds each inside its own limits).
        documentMaxMb:         10,
        documentMaxPages:      200,
        documentMaxChars:      200000,
        documentMaxPerMessage: 5,
        documentContextChars:  60000,
        // Context management: 0 = use the model's own window; summarize the start of a long chat near the limit.
        contextWindow:      0,
        autoCompact:        true,
        compactThreshold:   0.8,
    },
    ui: {
        markdownEnabled: true,
        enterToSend:     true,
        showTokens:      true,
    },
    // Floating Companion overlay (Clippy-style helper). Defaults to OFF; opt-in.
    companion: {
        enabled: false,
        // Empty = follow whichever assistant the user has marked active. Otherwise an explicit id.
        personaId: '',
        corner: 'bottom-right',
        offsetX: 24,
        offsetY: 24,
        opacity: 0.95,
        expanded: false,
        buttons: {
            ask: true,
            critique_last_image: true,
            help_with_prompt: true,
            suggest_preset: true,
            explain_feature: true,
            daily_tip: true,
        },
        chatter: {
            quietMode: false,
            greeting: true,
            reactions: false,
            idle: false,
            idleMinutes: 8,
            maxPerSession: 5,
            quietHours: false,
            quietStart: 22,
            quietEnd: 8,
        },
    },
    currentModel: null,
};

function llmaMergeSettings(defaults, stored) {
    const result = { ...defaults };
    for (const key of Object.keys(stored)) {
        if (typeof stored[key] === 'object' && !Array.isArray(stored[key]) && stored[key] !== null
            && typeof defaults[key] === 'object') {
            result[key] = llmaMergeSettings(defaults[key], stored[key]);
        } else {
            result[key] = stored[key];
        }
    }
    return result;
}

// -- Element Helpers --
function llmaSetEl(id, value, type = 'value') {
    const el = document.getElementById(id);
    if (!el) return;
    if (type === 'text') {
        const rounded = typeof value === 'number' ? +value.toFixed(2) : value;
        el.textContent = String(rounded);
    } else {
        el.value = value;
        // Core's number, slider and dropdown inputs size themselves and keep a slider in step on these events.
        if (el.classList.contains('auto-slider-number') || el.classList.contains('auto-number')) {
            el.dispatchEvent(new Event('input'));
            el.dispatchEvent(new Event('change'));
        }
        else if (el.classList.contains('auto-dropdown') && typeof autoSelectWidth == 'function') {
            autoSelectWidth(el);
        }
    }
}

function llmaSetElChecked(id, checked) {
    const el = document.getElementById(id);
    if (el) el.checked = checked;
}

/** Stroke icon paths (16x16 viewBox) for icon-only message actions. */
const LLMA_ICON_PATHS = {
    copy: '<rect x="5.5" y="5.5" width="8" height="8" rx="1.8"/><path d="M10.5 5.5V4A1.8 1.8 0 0 0 8.7 2.2H4A1.8 1.8 0 0 0 2.2 4v4.7A1.8 1.8 0 0 0 4 10.5h1.5"/>',
    regen: '<path d="M13.3 8A5.3 5.3 0 1 1 11.7 4.2"/><path d="M13.5 2.5v3h-3"/>',
    fork: '<circle cx="4.5" cy="3.5" r="1.5"/><circle cx="4.5" cy="12.5" r="1.5"/><circle cx="11.5" cy="5.5" r="1.5"/><path d="M4.5 5v6M11.5 7c0 2.5-3 2.5-7 4"/>',
    edit: '<path d="M2.5 13.5l.7-3L10.8 3a1.4 1.4 0 0 1 2 2l-7.6 7.6z"/><path d="M9.5 4.3l2.2 2.2"/>',
    trash: '<path d="M3 4.5h10M6.5 4.5V3h3v1.5M4.5 4.5l.6 8.5h5.8l.6-8.5"/>',
    prompt: '<path d="M2.5 8h9M8 4.5L11.5 8 8 11.5"/><path d="M13.5 3v10"/>',
    markdown: '<rect x="1.2" y="3.5" width="13.6" height="9" rx="1.6"/><path d="M3.8 10.3V5.8L6 8.3l2.2-2.5v4.5M11.6 5.8v4.3M9.9 8.5l1.7 1.8 1.7-1.8"/>',
    pin: '<path d="M9.5 2.5l4 4-1.8.7-2 2-.7 1.8-1.2-1.2-3.6 3.6-1.4-1.4 3.6-3.6-1.2-1.2 1.8-.7 2-2z"/>',
};

/**
 * Icon-only action button (hover tooltip + aria-label carry the name). `icon` is a key of LLMA_ICON_PATHS;
 * falls back to a text button when the icon is unknown.
 */
function llmaCreateIconBtn(icon, label, onClick, className = 'llma-msg-action-btn') {
    const btn = document.createElement('button');
    btn.type = 'button';
    btn.className = `${className} icon`;
    btn.title = label;
    btn.setAttribute('aria-label', label);
    if (LLMA_ICON_PATHS[icon]) {
        btn.innerHTML = `<svg width="15" height="15" viewBox="0 0 16 16" fill="none" stroke="currentColor" stroke-width="1.4" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true">${LLMA_ICON_PATHS[icon]}</svg>`;
    }
    else {
        btn.textContent = label;
    }
    btn.addEventListener('click', onClick);
    return btn;
}

/**
 * Generic action-button factory: a labeled <button> with a click handler.
 * Shared across message rows, attachment actions, etc.
 * @param {string} text - Button label.
 * @param {Function} onClick - Click handler.
 * @param {string} [className='llma-msg-action-btn'] - CSS class.
 * @returns {HTMLButtonElement}
 */
function llmaCreateActionBtn(text, onClick, className = 'llma-msg-action-btn') {
    const btn = document.createElement('button');
    btn.className = className;
    btn.textContent = text;
    btn.addEventListener('click', onClick);
    return btn;
}
