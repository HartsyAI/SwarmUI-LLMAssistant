import { test, expect } from '@playwright/test';
import { fileURLToPath } from 'node:url';

// Exercise the card script without creating, toggling or saving any backends on the test server.
test('a waiting advanced local card points to the standard local provider until disabled or running', async ({ page }) => {
    await page.setContent('<div id="backends_list"><div id="backend-card-3"><div class="card-body"><input value="saved"></div></div></div>');
    await page.addScriptTag({ content: `
        let backendsRevisedCallbacks = [], sessionReadyCallbacks = [];
        let backend_types = { other: { is_standard: false } };
        let backends_loaded = { 3: { id: 3, type: 'other', features: ['llm', 'local_llm'], enabled: true, status: 'waiting' } };
        function translate(text) { return text; }
        function createDiv(id, classes) { let div = document.createElement('div'); div.className = classes; return div; }
        function update(change) {
            Object.assign(backends_loaded[3], change);
            for (let callback of backendsRevisedCallbacks) callback();
        }
    ` });
    await page.addScriptTag({ path: fileURLToPath(new URL('../../Assets/llm-backend-cards.js', import.meta.url)) });
    await page.evaluate('sessionReadyCallbacks[0]()');
    let hint = page.locator('.llma-local-hint');
    await expect(hint).toContainText('LLM: Local (HartsyInference GGUF)');
    await page.evaluate('update({})');
    await expect(hint).toHaveCount(1);
    await page.evaluate('update({ enabled: false })');
    await expect(hint).toHaveCount(0);
    await page.evaluate('update({ enabled: true })');
    await expect(hint).toHaveCount(1);
    await page.evaluate('update({ status: "running" })');
    await expect(hint).toHaveCount(0);
    await page.evaluate('update({ status: "waiting", features: ["llm", "remote_llm"] })');
    await expect(hint).toHaveCount(0);
    await expect(page.locator('input')).toHaveValue('saved');
});
