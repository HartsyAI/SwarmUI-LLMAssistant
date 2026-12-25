/* One frame, reviewed in this tab before a local-only question. No chat attachment or automatic retries. */
const llmaSnapshot = (() => {
    function selected() {
        return LLMAState.availableModels?.find(m => m.id === LLMAState.currentModel
            && m.provider === 'hartsy-local' && Number.isInteger(m.backend_id) && m.backend_id >= 0
            && String(m.metadata?.vision) === 'true');
    }

    function refresh() {
        const button = document.getElementById('llma-snapshot-btn');
        if (!button) return;
        button.style.display = selected() && (navigator.mediaDevices?.getUserMedia || navigator.mediaDevices?.getDisplayMedia) ? '' : 'none';
        button.onclick = open;
    }

    function open() {
        const model = selected();
        if (!model || !session_id || document.querySelector('.llma-snapshot')) return;
        const { id, backend_id } = model;
        const session = session_id;
        const thread = LLMAState.activeThreadId;
        const version = llmaThreadNavigationVersion;
        const panel = document.createElement('dialog');
        panel.className = 'llma-snapshot';
        panel.setAttribute('aria-labelledby', 'llma-snapshot-title');
        const add = (tag, parent, text) => {
            const el = document.createElement(tag);
            if (text) el.textContent = translate(text);
            parent.appendChild(el);
            return el;
        };
        const title = add('h3', panel, 'Ask about a snapshot');
        title.id = 'llma-snapshot-title';
        add('div', panel, 'Local backend').append(' · ' + id + ' (#' + backend_id + ')');
        add('p', panel, 'Preview here first. Only Send frame shares the picture with your Swarm server. This question and answer stay out of chat history.');
        const video = add('video', panel);
        video.muted = video.playsInline = video.hidden = true;
        const image = add('img', panel);
        image.alt = translate('Frame to send');
        image.hidden = true;
        const question = add('textarea', panel);
        question.placeholder = translate('What would you like to know about this frame?');
        question.setAttribute('aria-label', translate('Question'));
        question.maxLength = 2000;
        question.hidden = true;
        const status = add('div', panel);
        status.setAttribute('role', 'status');
        const row = add('footer', panel);
        const button = (text, handler) => {
            const el = add('button', row, text);
            el.className = 'basic-button';
            el.type = 'button';
            el.onclick = handler;
            return el;
        };
        const camera = button('Camera', () => capture(false));
        const screen = button('Screen', () => capture(true));
        camera.hidden = !navigator.mediaDevices.getUserMedia;
        screen.hidden = !navigator.mediaDevices.getDisplayMedia;
        const freeze = button('Take frame', take);
        const send = button('Send frame', submit);
        const cancel = button('Cancel', close);
        freeze.hidden = send.hidden = true;
        let stream, timer, socket, frame;
        const watch = setInterval(() => { if (!current()) close(); }, 200);
        function current() {
            return panel.open && session === session_id && version === llmaThreadNavigationVersion
                && thread === LLMAState.activeThreadId && id === LLMAState.currentModel
                && backend_id === selected()?.backend_id && navigator.onLine !== false;
        }
        function stop() {
            clearTimeout(timer);
            stream?.getTracks().forEach(track => track.stop());
            stream = video.srcObject = null;
            video.hidden = freeze.hidden = true;
        }
        function close() {
            clearInterval(watch);
            stop();
            frame = null;
            image.removeAttribute('src');
            if (socket) {
                socket.onopen = socket.onmessage = socket.onclose = null;
                socket.close();
            }
            window.removeEventListener('pagehide', close);
            window.removeEventListener('offline', close);
            panel.onclose = null;
            panel.close();
            panel.remove();
        }
        async function capture(display) {
            if (!current()) return close();
            screen.disabled = camera.disabled = true;
            status.textContent = translate('Waiting for permission…');
            timer = setTimeout(close, 60000);
            try {
                const options = { video: true, audio: false };
                const source = display ? await navigator.mediaDevices.getDisplayMedia(options) : await navigator.mediaDevices.getUserMedia(options);
                // The browser picker can outlive the dialog.
                if (!current()) {
                    source.getTracks().forEach(track => track.stop());
                    return close();
                }
                stream = source;
                const track = source.getVideoTracks()[0];
                if (!track || track.readyState === 'ended') return close();
                track.addEventListener('ended', close, { once: true });
                video.srcObject = source;
                video.hidden = false;
                await video.play();
                if (!current()) return close();
                screen.hidden = camera.hidden = true;
                freeze.hidden = false;
                status.textContent = translate('Preview only. Take one frame to stop sharing.');
            }
            catch {
                stop();
                screen.disabled = camera.disabled = false;
                status.textContent = translate('Preview unavailable. Check permission or try another source.');
            }
        }
        function take() {
            if (!current() || !stream || !video.videoWidth || !video.videoHeight) return close();
            const canvas = document.createElement('canvas');
            const scale = Math.min(1, 1280 / Math.max(video.videoWidth, video.videoHeight));
            canvas.width = Math.max(1, Math.round(video.videoWidth * scale));
            canvas.height = Math.max(1, Math.round(video.videoHeight * scale));
            try {
                canvas.getContext('2d').drawImage(video, 0, 0, canvas.width, canvas.height);
                frame = canvas.toDataURL('image/png');
            }
            catch {
                return close();
            }
            finally {
                stop();
            }
            image.src = frame;
            send.hidden = image.hidden = question.hidden = false;
            send.disabled = true;
            question.oninput = () => { send.disabled = !question.value.trim(); };
            status.textContent = translate('Capture stopped. Review this frame before sending.');
            question.focus();
        }
        function submit() {
            if (!current() || !frame || socket || !question.value.trim()) return;
            const base = getWSAddress();
            if (!base) return close();
            send.hidden = true;
            question.readOnly = true;
            status.textContent = translate('Waiting for the local model…');
            socket = new WebSocket(base + '/API/LLMAssistantSnapshotWS');
            let answered = false;
            socket.onopen = () => {
                if (!current()) return close();
                socket.send(JSON.stringify({ session_id: session, model: id, backend_id, image: frame, question: question.value.trim() }));
                frame = null;
            };
            socket.onmessage = e => {
                if (!current()) return close();
                const result = JSON.parse(e.data);
                status.textContent = result.answer || result.error || translate('No answer received.');
                cancel.textContent = translate('Close');
                answered = true;
                socket.close();
            };
            socket.onclose = () => { if (!answered) close(); };
        }
        window.addEventListener('offline', close);
        window.addEventListener('pagehide', close);
        panel.onclose = close;
        panel.oncancel = e => { e.preventDefault(); close(); };
        document.body.appendChild(panel);
        panel.showModal();
    }

    return { refresh };
})();
