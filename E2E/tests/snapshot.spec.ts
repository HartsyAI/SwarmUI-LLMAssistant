import { test, expect } from '@playwright/test';
import { fileURLToPath } from 'node:url';

// Isolate browser permissions and transport. No camera, desktop, server or model sees a frame.
test.beforeEach(async ({ page }) => {
    await page.setContent('<button id="llma-snapshot-btn">Snapshot</button>');
    await page.evaluate(() => {
        const w = window as any;
        const canvas = document.createElement('canvas');
        canvas.width = 1920;
        canvas.height = 1080;
        const context = canvas.getContext('2d')!;
        const capture = async (options: any) => {
            w.options = options;
            const stream = canvas.captureStream();
            w.track = stream.getVideoTracks()[0];
            context.fillStyle = 'blue';
            context.fillRect(0, 0, 1920, 1080);
            if (w.delay) await new Promise(resolve => { w.release = resolve; });
            return stream;
        };
        Object.defineProperty(navigator, 'mediaDevices', { value: { getUserMedia: capture, getDisplayMedia: capture } });
        w.translate = (s: string) => s;
        w.session_id = 'initial';
        w.llmaThreadNavigationVersion = 1;
        w.LLMAState = { currentModel: 'example', availableModels: [{ id: 'example', provider: 'hartsy-local', backend_id: 7, metadata: { vision: 'true' } }] };
        w.getWSAddress = () => 'ws://localhost';
        w.framesSent = [];
        w.WebSocket = class {
            constructor(public url: string) { setTimeout(() => (this as any).onopen()); }
            send(data: string) {
                w.framesSent.push({ url: this.url, ...JSON.parse(data) });
                (this as any).onmessage({ data: JSON.stringify({ answer: '<b>blue</b>' }) });
            }
            close() { (this as any).onclose(); }
        };
    });
    await page.addScriptTag({ path: fileURLToPath(new URL('../../Assets/chat/chat-snapshot.js', import.meta.url)) });
    await page.evaluate('llmaSnapshot.refresh()');
});

test('freezes before consent and sends exactly the reviewed PNG once to the selected local model', async ({ page }) => {
    await page.getByText('Snapshot', { exact: true }).click();
    await page.getByText('Screen', { exact: true }).click();
    await page.getByText('Take frame').click();
    const image = page.locator('img');
    await expect(image).toHaveJSProperty('naturalWidth', 1280);
    const frame = await image.getAttribute('src');
    expect(await page.evaluate('[options.audio, track.readyState, framesSent.length]')).toEqual([false, 'ended', 0]);
    const send = page.getByText('Send frame', { exact: true });
    await expect(send).toBeDisabled();
    await page.locator('textarea').fill('Which color?');
    await send.click();
    await expect(page.getByRole('status')).toHaveText('<b>blue</b>');
    expect(await page.evaluate('framesSent')).toEqual([{ url: 'ws://localhost/API/LLMAssistantSnapshotWS', model: 'example',
        backend_id: 7, image: frame, session_id: 'initial', question: 'Which color?' }]);
});

for (const event of ['escape', 'offline', 'session', 'navigation', 'late permission']) {
    test('discards live preview on ' + event, async ({ page }) => {
        await page.getByText('Snapshot', { exact: true }).click();
        if (event === 'late permission') await page.evaluate('window.delay = true');
        await page.getByText('Camera', { exact: true }).click();
        if (event === 'late permission') {
            await page.getByText('Cancel', { exact: true }).click();
            await page.evaluate('window.release()');
        }
        else {
            await expect(page.getByText('Take frame')).toBeVisible();
            if (event === 'escape') await page.keyboard.press('Escape');
            if (event === 'offline') await page.evaluate("dispatchEvent(new Event('offline'))");
            if (event === 'session') await page.evaluate("session_id = 'other'");
            if (event === 'navigation') await page.evaluate('llmaThreadNavigationVersion++');
        }
        await expect(page.locator('dialog')).toHaveCount(0);
        await expect.poll(() => page.evaluate('track.readyState')).toBe('ended');
        expect(await page.evaluate('framesSent.length')).toBe(0);
    });
}

test('offers no capture for remote or unknown vision support', async ({ page }) => {
    for (const change of ["metadata.vision = 'false'", "metadata.vision = 'true'; LLMAState.availableModels[0].provider = 'other'"]) {
        await page.evaluate('LLMAState.availableModels[0].' + change + '; llmaSnapshot.refresh()');
        await expect(page.locator('#llma-snapshot-btn')).toBeHidden();
    }
});
