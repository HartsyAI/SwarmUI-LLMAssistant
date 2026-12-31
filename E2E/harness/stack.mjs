// Starts and stops the e2e stack: the scripted MockLLM server and a THROWAWAY SwarmUI instance that has only this
// extension enabled and one "LLM: Remote (OpenAI-Compatible)" backend pointed at the mock.
//
// It never touches the real Data/, Output/ or Models/ folders: Swarm runs with its own --data_dir, --settings_file and
// --backends_file under E2E/.run/, and Paths.OutputPath / Paths.ModelRoot point inside that folder too.
//
// Requires an existing SwarmUI build at <swarm root>/src/bin/live_release (build SwarmUI first, as launch-windows.bat does).
//
// Swarm runs from a PRIVATE root in the system temp folder (not under the extension, which would make a link cycle): links to the real SwarmUI folders, except that src/bin has only the
// built SwarmUI (linked) and src/Extensions has only this extension (linked). Core caches an extension's build under
// src/bin/extensions keyed on the extension's git HEAD and reuses it even when the files changed, and a SwarmUI you are running from
// the same checkout holds that cache locked. With its own src/bin, src/obj and src/Extensions the test instance always builds the
// extension fresh from the working tree, never touches or is blocked by your own instance, and loads no other extension.

import { spawn, spawnSync } from 'node:child_process';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const here = path.dirname(fileURLToPath(import.meta.url));
const e2eDir = path.resolve(here, '..');
const extensionDir = path.resolve(e2eDir, '..');
const extensionFolderName = path.basename(extensionDir);
const isWindows = process.platform === 'win32';

export const SWARM_PORT = Number(process.env.E2E_SWARM_PORT || 17801);
export const MOCK_PORT = Number(process.env.E2E_MOCK_PORT || 17802);
export const SWARM_URL = `http://localhost:${SWARM_PORT}`;
export const MOCK_URL = `http://localhost:${MOCK_PORT}`;

/** SwarmUI root: the folder holding src/Extensions/<this extension>, or E2E_SWARM_ROOT. */
export function swarmRoot() {
    if (process.env.E2E_SWARM_ROOT) {
        return path.resolve(process.env.E2E_SWARM_ROOT);
    }
    return path.resolve(extensionDir, '..', '..', '..');
}

function log(message) {
    console.log(`[e2e] ${message}`);
}

/** Runs a command to completion and throws with its output on failure. */
function run(command, args, options = {}) {
    let result = spawnSync(command, args, { encoding: 'utf8', ...options });
    if (result.status !== 0) {
        throw new Error(`${command} ${args.join(' ')} failed (${result.status}):\n${result.stdout || ''}\n${result.stderr || ''}`);
    }
}

/** Kills a process and everything it started. */
function killTree(child) {
    if (!child || child.exitCode !== null || !child.pid) {
        return;
    }
    if (isWindows) {
        spawnSync('taskkill', ['/PID', String(child.pid), '/T', '/F']);
    }
    else {
        try {
            process.kill(-child.pid, 'SIGKILL');
        }
        catch (e) {
            child.kill('SIGKILL');
        }
    }
}

/** Polls a URL until it answers 2xx, or throws once the deadline passes or the watched process exits. */
async function waitFor(url, label, timeoutMs, child) {
    let deadline = Date.now() + timeoutMs;
    while (Date.now() < deadline) {
        if (child && child.exitCode !== null) {
            throw new Error(`${label} exited early with code ${child.exitCode}. See E2E/.run/*.log`);
        }
        try {
            let response = await fetch(url);
            if (response.ok) {
                return;
            }
        }
        catch (e) {
            // not up yet
        }
        await new Promise(resolve => setTimeout(resolve, 1000));
    }
    throw new Error(`${label} did not answer ${url} within ${Math.round(timeoutMs / 1000)}s. See E2E/.run/*.log`);
}

/** Wait for this process to finish binding before sending requests to its port. */
async function waitForLog(file, marker, offset, label, child) {
    let deadline = Date.now() + 600000;
    while (Date.now() < deadline) {
        if (child.exitCode !== null || child.signalCode !== null) throw new Error(`${label} exited before it was ready.`);
        if (fs.readFileSync(file).subarray(offset).toString('utf8').includes(marker)) return;
        await new Promise(resolve => setTimeout(resolve, 500));
    }
    throw new Error(`${label} did not become ready.`);
}

/** Links (a junction on Windows) or copies one entry of the real SwarmUI folder into the private root. */
function linkEntry(from, to) {
    let stat = fs.statSync(from);
    if (stat.isDirectory()) {
        fs.symlinkSync(from, to, isWindows ? 'junction' : 'dir');
    }
    else {
        fs.copyFileSync(from, to);
    }
}

/** Builds the private SwarmUI root described at the top of this file and returns its path. */
function buildPrivateRoot(root, isolated = false, runDir = null) {
    let sandbox = isolated ? path.join(runDir, 'root') : path.join(os.tmpdir(), `llma-e2e-swarm-root-${SWARM_PORT}`);
    if (!isolated) fs.rmSync(sandbox, { recursive: true, force: true }); // removes the links, never what they point to
    let skipTop = new Set(['src', 'Data', 'Output', 'Models', '.git', '.vs', 'node_modules']);
    fs.mkdirSync(path.join(sandbox, 'src', 'bin'), { recursive: true });
    fs.mkdirSync(path.join(sandbox, 'src', 'Extensions'), { recursive: true });
    for (let entry of fs.readdirSync(root)) {
        if (!skipTop.has(entry)) {
            linkEntry(path.join(root, entry), path.join(sandbox, entry));
        }
    }
    for (let entry of fs.readdirSync(path.join(root, 'src'))) {
        if (!['bin', 'obj', 'Extensions'].includes(entry)) {
            linkEntry(path.join(root, 'src', entry), path.join(sandbox, 'src', entry));
        }
    }
    linkEntry(path.join(root, 'src', 'bin', 'live_release'), path.join(sandbox, 'src', 'bin', 'live_release'));
    linkEntry(extensionDir, path.join(sandbox, 'src', 'Extensions', extensionFolderName));
    return sandbox;
}

/** Writes a safetensors file that is only a header: each name is a tiny tensor, so core classifies the model from its keys and there are no real weights. Optional metadata becomes the header's __metadata__ map. */
function writeHeaderOnlySafetensors(file, tensorNames, metadata = null) {
    let header = metadata ? { __metadata__: metadata } : {};
    tensorNames.forEach((name, i) => {
        header[name] = { dtype: 'F16', shape: [1], data_offsets: [i * 2, i * 2 + 2] };
    });
    let json = Buffer.from(JSON.stringify(header), 'utf8');
    let length = Buffer.alloc(8);
    length.writeBigUInt64LE(BigInt(json.length));
    fs.writeFileSync(file, Buffer.concat([length, json, Buffer.alloc(tensorNames.length * 2)]));
}

/** Writes the throwaway Swarm data folder and returns its paths. */
function seedData(runDir, multiUser = false) {
    let dataDir = path.join(runDir, 'data');
    let outputDir = path.join(runDir, 'output');
    let modelsDir = path.join(runDir, 'models');
    for (let dir of [dataDir, outputDir, path.join(modelsDir, 'llm'), path.join(modelsDir, 'Stable-Diffusion'), path.join(modelsDir, 'Lora')]) {
        fs.mkdirSync(dir, { recursive: true });
    }
    // Header-only files distinguish the shared LLM catalog from a second unfiltered host scan.
    let gguf = Buffer.alloc(24);
    gguf.write('GGUF');
    gguf.writeUInt32LE(3, 4);
    for (let name of ['e2e-chat.gguf', 'mmproj-e2e.gguf']) {
        fs.writeFileSync(path.join(modelsDir, 'llm', name), gguf);
    }
    // Three image models with no weights: one whose keys make core classify it as Ideogram 4, and one core cannot place (for the prompt styles specs).
    writeHeaderOnlySafetensors(path.join(modelsDir, 'Stable-Diffusion', 'e2e-ideogram-4.safetensors'),
        ['embed_image_indicator.weight', 'llm_cond_proj.weight', 't_embedding.mlp_in.weight', 'layers.0.attention.qkv.weight']);
    writeHeaderOnlySafetensors(path.join(modelsDir, 'Stable-Diffusion', 'e2e-mystery.safetensors'), ['some.unrelated.weight']);
    // An unplaceable model whose own header says it takes JSON prompts with boxes (the modelspec.prompt_* keys a tool that makes the file may write).
    writeHeaderOnlySafetensors(path.join(modelsDir, 'Stable-Diffusion', 'e2e-declared-json.safetensors'), ['some.unrelated.weight'],
        { 'modelspec.prompt_format': 'json', 'modelspec.prompt_negative': 'none', 'modelspec.prompt_supports': 'boxes, bogus', 'modelspec.prompt_boxes': 'yxyx-1000' });
    // For the style pack specs: models whose few header keys make core classify them as Flux.3 Klein, MOSS Image, Fibo 2 and Chroma (the detection rules are in core's T2IModelClassSorter).
    let sd = name => path.join(modelsDir, 'Stable-Diffusion', name);
    writeHeaderOnlySafetensors(sd('e2e-flux-3.safetensors'), ['content_mode_blocks.image.0.attn_out.weight', 'single_stream_modulations.txt.lin.weight']);
    writeHeaderOnlySafetensors(sd('e2e-moss-image.safetensors'), ['shared_block_modulation.weight', 'layers.0.proj.ffn_up_gate.weight']);
    writeHeaderOnlySafetensors(sd('e2e-fibo-2.safetensors'), ['perceiver.layers.0.self_attention.to_q.weight', 'noise_refiner.0.feed_forward.w13.weight', 'layers.43.feed_forward.w13.weight']);
    writeHeaderOnlySafetensors(sd('e2e-chroma.safetensors'), ['distilled_guidance_layer.in_proj.bias', 'double_blocks.0.img_attn.proj.bias']);
    // For the image catalog tools: an unplaceable model whose header gives a title, a trigger phrase and usage notes, and a LoRA with a trigger phrase and tags.
    writeHeaderOnlySafetensors(path.join(modelsDir, 'Stable-Diffusion', 'e2e-hinted.safetensors'), ['some.unrelated.weight'],
        { 'modelspec.title': 'E2E Hinted Model', 'modelspec.usage_hint': 'Write short comma separated tags.', 'modelspec.trigger_phrase': 'hinted_token' });
    writeHeaderOnlySafetensors(path.join(modelsDir, 'Lora', 'e2e-style-lora.safetensors'), ['some.unrelated.weight'],
        { 'modelspec.title': 'E2E Style LoRA', 'modelspec.trigger_phrase': 'e2estyle token', 'modelspec.tags': 'style, e2e' });
    let slash = p => p.replace(/\\/g, '/');
    let settings = [
        'IsInstalled: true',
        'InstallDate: 2025-01-01',
        'InstallVersion: e2e',
        'LaunchMode: none',
        ...(multiUser ? ['UserAuthorization:', '\tAuthorizationRequired: true', '\tAllowLocalhostBypass: false', '\tRegistration:', '\t\tAllowRegistration: true', '\t\tSimplePasswordRegistration: true', '\t\tNewUserDefaultRole: poweruser'] : []),
        'Maintenance:',
        '\tCheckForUpdates: false',
        'Paths:',
        `\tModelRoot: ${slash(modelsDir)}`,
        `\tOutputPath: ${slash(outputDir)}`,
        ''
    ].join('\n');
    let backends = [
        '0:',
        '\ttype: llmassistant-openai',
        '\ttitle: Mock LLM',
        '\tenabled: true',
        '\tsettings:',
        `\t\tAddress: ${MOCK_URL}`,
        '\t\tDefaultModel: mock-model',
        '\t\tConnectionAttemptTimeoutSeconds: 5',
        ''
    ].join('\n');
    let settingsFile = path.join(dataDir, 'Settings.fds');
    let backendsFile = path.join(dataDir, 'Backends.fds');
    fs.writeFileSync(settingsFile, settings);
    fs.writeFileSync(backendsFile, backends);
    return { dataDir, settingsFile, backendsFile };
}

/** Starts the mock and Swarm; resolves with { stop() } once both answer. */
export async function startStack({ isolated = false, multiUser = isolated } = {}) {
    let root = swarmRoot();
    let swarmDll = path.join(root, 'src', 'bin', 'live_release', 'SwarmUI.dll');
    if (!fs.existsSync(swarmDll)) {
        throw new Error(`SwarmUI is not built: ${swarmDll} is missing. Build SwarmUI first (dotnet build src/SwarmUI.csproj --configuration Release -o src/bin/live_release).`);
    }
    // Windows TEMP may contain an 8.3 alias. Use the same long root as Swarm's output path check.
    let temporaryRoot = fs.realpathSync.native(os.tmpdir());
    let runDir = isolated ? fs.mkdtempSync(path.join(temporaryRoot, 'llma-e2e-isolated-data-')) : path.join(e2eDir, '.run');
    if (!isolated) fs.rmSync(runDir, { recursive: true, force: true });
    fs.mkdirSync(runDir, { recursive: true });

    let mock, swarm;
    try {

    log('building MockLLM...');
    let mockDir = path.join(e2eDir, 'MockLLM');
    if (isolated) {
        let privateMock = path.join(runDir, 'mock-project');
        fs.mkdirSync(privateMock, { recursive: true });
        for (let file of ['MockLLM.csproj', 'Program.cs']) fs.copyFileSync(path.join(mockDir, file), path.join(privateMock, file));
        mockDir = privateMock;
    }
    let mockProject = path.join(mockDir, 'MockLLM.csproj');
    run('dotnet', ['build', mockProject, '-c', 'Release', '--nologo', '-v', 'q']);
    let mockDll = path.join(mockDir, 'bin', 'Release', 'net8.0', 'MockLLM.dll');
    let mockLogPath = path.join(runDir, 'mock.log');
    let mockLog = fs.openSync(mockLogPath, 'w');
    mock = spawn('dotnet', [mockDll, '--port', String(MOCK_PORT)], {
        stdio: ['ignore', mockLog, mockLog],
        detached: !isWindows
    });
    fs.closeSync(mockLog);
    if (isolated) await waitForLog(mockLogPath, '[MockLLM] Listening', 0, 'MockLLM', mock);
    await waitFor(`${MOCK_URL}/__health`, 'MockLLM', 30000, mock);
    log(`MockLLM up on ${MOCK_URL}`);

    let seeded = seedData(runDir, multiUser);
    let sandbox = buildPrivateRoot(root, isolated, runDir);
    log('starting throwaway SwarmUI (it builds the extension first, which takes a minute or two)...');
    let swarmLogPath = path.join(runDir, 'swarm.log');
    let launchSwarm = () => {
        let swarmLog = fs.openSync(swarmLogPath, 'a');
        let child = spawn('dotnet', [
        path.join(sandbox, 'src', 'bin', 'live_release', 'SwarmUI.dll'),
        '--environment', 'dev',
        '--launch_mode', 'none',
        '--host', 'localhost',
        '--port', String(SWARM_PORT),
        '--data_dir', seeded.dataDir,
        '--settings_file', seeded.settingsFile,
        '--backends_file', seeded.backendsFile
    ], {
        cwd: sandbox,
        env: { ...process.env, ASPNETCORE_ENVIRONMENT: 'Development', DOTNET_CLI_UI_LANGUAGE: 'en', DOTNET_CLI_TELEMETRY_OPTOUT: '1' },
        stdio: ['ignore', swarmLog, swarmLog],
        detached: !isWindows
        });
        fs.closeSync(swarmLog);
        return child;
    };
    swarm = launchSwarm();
    let restart = async (whileStopped = null) => {
        let exited = swarm.exitCode !== null || swarm.signalCode !== null ? Promise.resolve() : new Promise(resolve => swarm.once('exit', resolve));
        killTree(swarm);
        await exited;
        if (whileStopped) await whileStopped();
        let offset = fs.statSync(swarmLogPath).size;
        swarm = launchSwarm();
        if (isolated) await waitForLog(swarmLogPath, 'is now running.', offset, 'SwarmUI restart', swarm);
        await waitFor(`${SWARM_URL}/`, 'SwarmUI restart', 600000, swarm);
    };
    let stop = () => {
        killTree(swarm);
        killTree(mock);
    };
    try {
        if (isolated) await waitForLog(swarmLogPath, 'is now running.', 0, 'SwarmUI', swarm);
        await waitFor(`${SWARM_URL}/`, 'SwarmUI', 600000, swarm);
    }
    catch (e) {
        stop();
        throw e;
    }
    // Swarm answers even when the extension failed to build, which would make every spec fail with a confusing timeout.
    let swarmLogText = fs.readFileSync(path.join(runDir, 'swarm.log'), 'utf8');
    if (!swarmLogText.includes('[LLMAssistant] Initialized.')) {
        stop();
        let problems = swarmLogText.split('\n').filter(l => /error|failed/i.test(l)).slice(0, 8).join('\n');
        throw new Error(`SwarmUI is up but the LLM Assistant extension did not load. First errors in E2E/.run/swarm.log:\n${problems}`);
    }
    log(`SwarmUI up on ${SWARM_URL}`);
    // Isolated test roots are generated directly under the system temp directory. Never remove a caller-supplied path.
    let dispose = async () => {
        let exits = [swarm, mock].map(child => child.exitCode !== null || child.signalCode !== null
            ? Promise.resolve() : new Promise(resolve => child.once('exit', resolve)));
        stop();
        await Promise.all(exits);
        if (isolated) {
            for (let dir of [runDir]) {
                if (path.dirname(dir) !== temporaryRoot || !path.basename(dir).startsWith('llma-e2e-isolated-data-')) {
                    throw new Error('Refusing to remove a non-isolated test directory.');
                }
                fs.rmSync(dir, { recursive: true, force: true });
            }
        }
    };
    return { stop, restart, dispose, runDir };
    }
    catch (error) {
        let children = [swarm, mock].filter(Boolean);
        let exits = children.map(child => child.exitCode !== null || child.signalCode !== null
            ? Promise.resolve() : new Promise(resolve => child.once('exit', resolve)));
        for (let child of children) killTree(child);
        await Promise.all(exits);
        if (isolated && path.dirname(runDir) === temporaryRoot && path.basename(runDir).startsWith('llma-e2e-isolated-data-')) {
            fs.rmSync(runDir, { recursive: true, force: true });
        }
        throw error;
    }
}

/** Command line use: `node harness/stack.mjs` keeps the stack running until Ctrl+C, for poking at it by hand. */
if (process.argv[1] && path.resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
    let stack = await startStack();
    log('stack is running. Ctrl+C to stop.');
    let shutdown = () => {
        stack.stop();
        process.exit(0);
    };
    process.on('SIGINT', shutdown);
    process.on('SIGTERM', shutdown);
    await new Promise(() => { });
}
