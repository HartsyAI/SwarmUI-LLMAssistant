import { test, expect, type Page } from '@playwright/test';
import { fileURLToPath } from 'node:url';

test('local card preserves conflicting pins and keeps forced placement editable', async ({ page }) => {
    await page.setContent(`<div id="backends_list"><div id="backend-card-3"><div class="card-body">
        <div class="auto-input"><select data-name="Device"><option>auto</option><option>cuda</option><option>cpu</option></select></div>
        <div class="auto-input"><select data-name="GPUDeviceId"><option>0</option><option>1</option></select></div>
        <div class="auto-input"><input data-name="AllowedGpus"></div>
        <div class="auto-input"><input type="number" data-name="StreamingTextMiB" value="12288"></div>
        <div class="auto-input"><select data-name="Placement"><option>auto</option><option>split</option><option>offload</option></select></div>
        <div class="auto-input"><input type="checkbox" data-name="AllowMultiGpu" checked></div>
        <div class="auto-input"><input type="checkbox" data-name="AllowCpuCompute" checked></div>
        <div class="auto-input"><input type="checkbox" data-name="AllowCpuFallback" checked></div>
        <div class="auto-input"><input type="checkbox" data-name="AllowCpuOffload" checked></div>
    </div></div></div>`);
    await page.addScriptTag({ content: `
        let backendsRevisedCallbacks = [], sessionReadyCallbacks = [];
        let backends_loaded = { 3: { id: 3, type: 'llmassistant-hartsy-local', settings: { Placement: 'split', GPUDeviceId: 1 } } };
        function translate(text) { return text; }
        function createDiv(id, classes) { let div = document.createElement('div'); div.className = classes; return div; }
        function genericRequest(route, settings, reply) {
            if (settings.device == 'cpu') reply({ kind: 'cpu', values: ['0'], names: ['CPU'] });
            else if (!settings.allowed_gpus) reply({ kind: 'cuda', values: ['0','1'], names: ['CUDA 0','CUDA 1'] });
            else if (settings.allowed_gpus == 'cuda:1') reply({ kinds: ['cuda','cuda'], values: ['0','1'], names: ['Auto (first choice cuda:1)','cuda:1'], allows_cuda_split: false });
            else if (settings.device == 'cuda') reply({ reason: 'Allowed GPUs contains no cuda device.' });
            else reply({ kinds: ['vulkan','vulkan'], values: ['0','2'], names: ['Auto (first choice vulkan:2)','vulkan:2'] });
        }
    ` });
    await page.addScriptTag({ path: fileURLToPath(new URL('../../Assets/llm-backend-cards.js', import.meta.url)) });
    await page.evaluate('sessionReadyCallbacks[0]()');
    const device = page.locator('[data-name="Device"]');
    const gpu = page.locator('[data-name="GPUDeviceId"]');
    const placement = page.locator('[data-name="Placement"]');
    const streaming = page.locator('.llma-card-section-memory [data-name="StreamingTextMiB"]');
    await expect(streaming.locator('..')).toHaveClass(/llma-card-inactive/);
    const warning = page.locator('.llma-device-warning');
    await expect(gpu.locator('option:checked')).toHaveText('CUDA 1');
    const multiGpu = page.locator('[data-name="AllowMultiGpu"]');
    const cpuOffload = page.locator('[data-name="AllowCpuOffload"]');
    const cpuCompute = page.locator('[data-name="AllowCpuCompute"]');
    await page.locator('.llma-card-section-routes .llma-card-section-header').click();
    await multiGpu.uncheck();
    await expect(warning).toContainText('Allow Multiple GPUs');
    await expect(placement).toHaveValue('split');
    await multiGpu.check();
    await expect(warning).toHaveCount(0);
    const allowed = page.locator('[data-name="AllowedGpus"]');
    await allowed.fill('cuda:1');
    await allowed.dispatchEvent('change');
    await expect(warning).toContainText('two CUDA devices in Allowed GPUs');
    await expect(gpu).toHaveValue('1');
    await expect(placement).toHaveValue('split');
    await placement.selectOption('auto');
    await expect(warning).toHaveCount(0);
    await allowed.fill('');
    await allowed.dispatchEvent('change');
    await placement.selectOption('split');
    await expect(warning).toHaveCount(0);
    await placement.selectOption('offload');
    await cpuCompute.uncheck();
    await expect(warning).toHaveCount(0);
    await cpuOffload.uncheck();
    await expect(warning).toContainText('Allow CPU Offload');
    await cpuOffload.check();
    await placement.selectOption('split');
    await page.locator('[data-name="AllowedGpus"]').evaluate((input: HTMLInputElement) => {
        input.value = 'vulkan:2';
        input.dispatchEvent(new Event('change', { bubbles: true }));
    });
    await expect(gpu).toHaveValue('1');
    await expect(warning).toContainText('outside Allowed GPUs');
    await gpu.selectOption('0');
    await expect(gpu.locator('option')).toHaveText(['Auto (first choice vulkan:2)', 'vulkan:2']);
    await expect(warning).toContainText('Placement to Auto');
    await device.selectOption('cuda');
    await expect(warning).toContainText('no cuda device');
    await expect(gpu).not.toContainText('CUDA 1');
    await device.selectOption('cpu');
    await expect(streaming.locator('..')).not.toHaveClass(/llma-card-inactive/);
    await expect(streaming).toHaveValue('12288');
    await expect(allowed).toHaveValue('vulkan:2');
    await expect(placement).toHaveValue('split');
    await expect(warning).toContainText('Placement to Auto');
    await expect(placement.locator('..')).not.toHaveClass(/llma-card-inactive/);
    await placement.selectOption('auto');
    await expect(warning).toContainText('Allow CPU Compute');
    await cpuCompute.check();
    await page.locator('[data-name="AllowCpuFallback"]').uncheck();
    await expect(warning).toHaveCount(0);
    // Simulate a new session in which the unrestricted device probe can only use the CPU.
    await page.evaluate(`llmBackendCards.gpuLists = {};
        genericRequest = (route, settings, reply) => reply({ kind: 'cpu', values: ['0'], names: ['CPU'] });`);
    await page.locator('[data-name="AllowedGpus"]').fill('');
    await page.locator('[data-name="AllowedGpus"]').dispatchEvent('change');
    await device.selectOption('auto');
    await expect(warning).toContainText('Allow CPU Fallback');
    await device.selectOption('cpu');
    await expect(warning).toHaveCount(0);
});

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

test('local placement explains shared RAM once and keeps the engine heap warning intact', async ({ page }) => {
    await page.setContent('<select></select>');
    await page.addScriptTag({ content: 'function translate(text) { return text; }' });
    await page.addScriptTag({ path: fileURLToPath(new URL('../../Assets/utils.js', import.meta.url)) });
    const reason = 'Vulkan heap space is estimated without VK_EXT_memory_budget. "Other apps" may use it.';
    await page.evaluate(placement_reason => {
        const option = (0, eval)('llmaModelOptionHtml');
        document.querySelector('select')!.innerHTML = ['true', 'false', undefined].map((shares_host_memory, i) =>
            option({ id: 'model-' + i, metadata: { placement: 'GPU vulkan:2', placement_reason,
                device_budget_estimated: 'true', shares_host_memory } })).join('');
    }, reason);
    const options = page.locator('option');
    await expect(options.first()).toHaveText('model-0 · Vulkan GPU 2');
    const title = 'GPU vulkan:2: ' + reason;
    await expect(options.first()).toHaveAttribute('title', title + '\nThe GPU shares system RAM. Its allocations count toward the RAM budget.');
    await expect(options.nth(1)).toHaveAttribute('title', title);
    await expect(options.nth(2)).toHaveAttribute('title', title);
});

test('the model picker distinguishes independent copies from a single GPU split', async ({ page }) => {
    await page.setContent('<select></select>');
    await page.addScriptTag({ content: 'function translate(text) { return text; }' });
    await page.addScriptTag({ path: fileURLToPath(new URL('../../Assets/utils.js', import.meta.url)) });
    const reason = 'CPU — Fits.\nOffload on cuda:1 — Retried. Cache fits.\nGPU vulkan:2 (shares system RAM) — Estimated.';
    await page.evaluate(placement_reason => {
        const option = (0, eval)('llmaModelOptionHtml');
        document.querySelector('select')!.innerHTML =
            option({ id: 'model', metadata: { placement: 'CPU / Offload on cuda:1 / GPU vulkan:2', placement_reason,
                device_budget_estimated: 'true', shares_host_memory: 'true' } })
            + option({ id: 'split', metadata: { placement: 'Split cuda:0 + cuda:1' } });
    }, reason);
    const options = page.locator('option');
    await expect(options.first()).toHaveText('model · CPU / GPU 1 offload / Vulkan GPU 2');
    await expect(options.first()).toHaveAttribute('title', reason);
    await expect(options.nth(1)).toHaveText('split · GPU 0+1');
});

async function setupCompare(page: Page) {
    await page.setContent('<div id="llma-messages"></div>');
    await page.addScriptTag({ content: `
        function translate(text) { return text; }
        const llmaActions = { emptyBar: () => document.createElement('div'), busy: () => false, turnWatcher: () => () => {} };
        const llmaModelPages = { paged: false }, llmaA11y = { announce() {} }, llmaInstructions = {};
        function llmaLoadModels() {}
        function llmaSetStreaming() {}
        function llmaTurnToolWarnings() { return () => {}; }
        let outgoing;
        function makeWSRequest(name, payload) { outgoing = payload.models.map(({ backendId, device }) => ({ backendId, device })); }
        function llmaCreateActionBtn() { return document.createElement('button'); }
        function llmaRoundLimitLabel() { return ''; }
        function llmaHistoryOmissionLabels() { return []; }
        function llmaRenderAssistantContent() { return ''; }
        let saved, notices = [];
        function llmaSetSessionState(state) { saved = structuredClone(state.laneBackends); }
    ` });
    for (const script of ['utils.js', 'chat/chat-compare.js']) {
        await page.addScriptTag({ path: fileURLToPath(new URL('../../Assets/' + script, import.meta.url)) });
    }
}

test('local compare preserves Auto and warns only for matching fixed devices', async ({ page }) => {
    await setupCompare(page);
    await page.evaluate(`
        llmaShowToast = message => notices.push(message);
        LLMAState.currentModel = 'a';
        LLMAState.compareModelB = 'b';
        LLMAState.availableModels = ['a', 'b'].map(id => ({
            id, backend_id: 3, metadata: { device: 'cuda:1', devices: 'auto,cuda:1,cuda:0,cpu' }
        }));
        LLMAState.allNodes = ['a', 'b'].map((model, lane) => ({
            id: model, role: 'assistant', groupId: 'example', lane, meta: { model, device: 'auto' }
        }));
        llmaSetupCompare();
        llmaRenderCompareGroupHistory('example');
    `);
    const lanes = page.locator('.llma-compare-device-sel');
    await expect(lanes).toHaveCount(2);
    await expect(lanes.first().locator('option')).toHaveText(['Auto', 'GPU 1', 'GPU 0', 'CPU']);
    await expect(lanes.last()).toHaveValue('3|auto');
    await lanes.first().selectOption('3|cuda:1');
    await lanes.first().selectOption('3|auto');
    expect(await page.evaluate('saved[0]')).toEqual({ backendId: 3, device: 'auto' });
    expect(await page.evaluate('notices')).toEqual([]);
    await lanes.first().selectOption('3|cuda:0');
    await lanes.last().selectOption('3|cuda:0');
    expect(await page.evaluate('notices.length')).toBe(1);
    expect(await page.evaluate('notices[0]')).toContain('GPU 0');
});

test('local compare restores the second Auto backend and sends the same policy choice', async ({ page }) => {
    await setupCompare(page);
    await page.evaluate(`
        LLMAState.availableModels = [0, 7].map(backend_id => ({
            id: 'model', provider: 'hartsy-local', backend_id,
            metadata: { devices: backend_id === 0 ? 'auto,cuda:0' : 'auto,cuda:1' }
        }));
        LLMAState.messages = [{ id: 'example', role: 'user' }];
        LLMAState.allNodes = [0, 7].map((backendId, lane) => ({
            id: 'reply-' + lane, role: 'assistant', groupId: 'example', lane,
            meta: { model: 'model', device: 'auto', backendId }
        }));
        llmaSetupCompare();
        llmaRestoreCompareFromThread();
        llmaRenderCompareGroupHistory('example');
    `);
    const lanes = page.locator('.llma-compare-device-sel');
    await expect(lanes.first().locator('option')).toHaveText(['Auto · Backend #0', 'GPU 0', 'Auto · Backend #7', 'GPU 1']);
    await expect(lanes.first()).toHaveValue('0|auto');
    await expect(lanes.last()).toHaveValue('7|auto');
    await page.evaluate("llmaStreamCompare({ threadId: 'example' }, 'next')");
    expect(await page.evaluate('outgoing')).toEqual([{ backendId: 0, device: 'auto' }, { backendId: 7, device: 'auto' }]);
});

test('compare refuses a removed backend zero until a remaining option is selected', async ({ page }) => {
    await setupCompare(page);
    await page.evaluate(`
        LLMAState.availableModels = [{ id: 'model', backend_id: 7, metadata: { devices: 'auto' } }];
        LLMAState.messages = [{ id: 'example', role: 'user' }];
        LLMAState.allNodes = [0, 7].map((backendId, lane) => ({
            id: 'reply-' + lane, role: 'assistant', groupId: 'example', lane,
            meta: { model: 'model', device: 'auto', backendId }
        }));
        llmaSetupCompare();
        llmaRestoreCompareFromThread();
        llmaRenderCompareGroupHistory('example');
        llmaStreamCompare({}, 'next', { refused: error => notices.push(error) });
    `);
    expect(await page.evaluate('notices[0]')).toContain('Backend #0');
    expect(await page.evaluate('outgoing')).toBeUndefined();
    expect(await page.evaluate('LLMAState.allNodes.length')).toBe(2);
    expect(await page.evaluate('LLMAState.laneBackends[0]')).toEqual({ backendId: 0, device: 'auto' });
    const choices = page.locator('.llma-compare-device-sel[data-lane="0"]');
    await expect(choices).toHaveCount(1);
    await expect(choices.locator('option:checked')).toHaveText('Auto · Backend #0 (unavailable)');
    await choices.selectOption('7|auto');
    await page.evaluate("llmaStreamCompare({ threadId: 'example' }, 'next')");
    expect(await page.evaluate('outgoing[0]')).toEqual({ backendId: 7, device: 'auto' });
});

test('compare keeps a denied device pinned even with another Auto choice on the same backend', async ({ page }) => {
    await setupCompare(page);
    await page.evaluate(`
        LLMAState.currentModel = 'model';
        LLMAState.compareModelB = 'model';
        LLMAState.availableModels = [{ id: 'model', backend_id: 7, metadata: { devices: 'auto,cuda:0' } }];
        LLMAState.laneBackends = { 1: { backendId: 7, device: 'cuda:1' } };
        llmaSetupCompare();
        llmaStreamCompare({}, 'next', { refused: error => notices.push(error) });
    `);
    expect(await page.evaluate('notices[0]')).toContain('GPU 1');
    expect(await page.evaluate('outgoing')).toBeUndefined();
    expect(await page.evaluate('LLMAState.laneBackends[1]')).toEqual({ backendId: 7, device: 'cuda:1' });
    const choices = page.locator('.llma-compare-device-sel[data-lane="1"]');
    await expect(choices.locator('option:checked')).toBeDisabled();
    await choices.selectOption('7|cuda:0');
    await page.evaluate("llmaStreamCompare({ threadId: 'example' }, 'next')");
    expect(await page.evaluate('outgoing[1]')).toEqual({ backendId: 7, device: 'cuda:0' });
});

test('compare restores older device-only replies and remote lanes', async ({ page }) => {
    await setupCompare(page);
    await page.evaluate(`
        LLMAState.availableModels = [
            { id: 'model', backend_id: 3, metadata: { devices: 'auto,cuda:0' } },
            { id: 'model', backend_id: 7, metadata: { devices: 'auto,cuda:1' } },
            { id: 'remote', backend_id: 9, provider: 'openai' }
        ];
        LLMAState.messages = [{ id: 'example', role: 'user' }];
        LLMAState.allNodes = [{ model: 'model', device: 'cuda:1' }, { model: 'remote', device: 'cloud' }].map((meta, lane) => ({
            id: 'reply-' + lane, role: 'assistant', groupId: 'example', lane, meta
        }));
        llmaSetupCompare();
        llmaRestoreCompareFromThread();
        llmaStreamCompare({ threadId: 'example' }, 'next');
    `);
    expect(await page.evaluate('outgoing')).toEqual([{ backendId: 7, device: 'cuda:1' }, { backendId: 9, device: 'cloud' }]);
});

test('local compare retains a saved policy when the second backend arrives on a later page', async ({ page }) => {
    await setupCompare(page);
    await page.evaluate(`
        LLMAState.availableModels = [{ id: 'model', provider: 'hartsy-local', backend_id: 3, metadata: { devices: 'auto,cuda:0' } }];
        LLMAState.messages = [{ id: 'example', role: 'user' }];
        LLMAState.allNodes = [3, 7].map((backendId, lane) => ({
            id: 'reply-' + lane, role: 'assistant', groupId: 'example', lane,
            meta: { model: 'model', device: 'auto', backendId }
        }));
        llmaSetupCompare();
        llmaRestoreCompareFromThread();
        llmaRenderCompareGroupHistory('example');
        LLMAState.availableModels.push({ id: 'model', provider: 'hartsy-local', backend_id: 7, metadata: { devices: 'auto,cuda:1' } });
        llmaCompareOnModelsLoaded();
    `);
    await expect(page.locator('.llma-compare-device-sel').last()).toHaveValue('7|auto');
    await page.evaluate("llmaStreamCompare({ threadId: 'example' }, 'next')");
    expect(await page.evaluate('outgoing[1]')).toEqual({ backendId: 7, device: 'auto' });
});
