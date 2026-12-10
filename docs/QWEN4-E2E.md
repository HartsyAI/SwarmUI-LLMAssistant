# Qwen4-35B-A3B end to end: Linux box runbook

How to point the LLM Assistant at Qwen4-35B-A3B on the local engine and run the coding-agent check
(`E2E/live/scenarios/95-coding-agent.spec.ts`) against it. Written for the RTX 4090 + RTX 3060 Linux box and the file
`/mnt/model-storage/Models/llm/qwen4-35b-a3b-gguf/Qwen4-35B-A3B-Uncensored-AD-Q4_K_M.gguf` (38.5 GB: it fits neither card nor
both, so the engine splits it over both cards and keeps part of the experts in RAM).

## How the extension reaches the model

In process. The backend type `llmassistant-hartsy-local` ("LLM: Local", `Backends/HartsyLocalLLMProvider.cs`) holds its own
HartsyInference engine (the `HartsyInference` NuGet package, the newest one at build time) and sends each request to
`ITextService.StreamAsync` as a `TextRequest`. No HTTP server and no `/v1/chat/completions` are involved; the
HartsyInference image backend extension is a separate engine and does not serve chat. The model list is every `*.gguf`
under `<model root>/llm` (subfolders included), named by file name; an `mmproj-*.gguf` beside it is the vision sidecar.

What the check needs from the engine: 2.0.0-alpha.476 or later (Qwen4 text, tools, reasoning, image input on CUDA).

## What the check does

One test per step, each with its time, its rate and the usage it reported, in `E2E/.run/live/report.md`:

| Step | Checks |
|---|---|
| 1 | The model is in the list (family, context, vision, placement) |
| 2 | A plain reply streams; the model is then listed as loaded, with where the engine put it (`Split cuda:0 + cuda:1` and so on) |
| 3 | With Thinking on, the reasoning streams inside a think block and the answer after it, uncut |
| 4 | A coding task takes two or more tool calls with each result fed back: with the code tools on, `code_write` then `code_read` on a file of its own in the chat's workspace (reverted after); otherwise `swarm_docs` list then read |
| 5 | About 20,000 tokens of pasted C# with one fact in the middle; the answer, the prompt size and the time to the first text |
| 6 | An image question (red and blue halves) in a chat with tools on; skipped when the model is not listed with `vision` |
| 7 | Stop 20 chunks into a long reply: the turn ends as stopped within 15 s and the partial reply is saved |
| 8 | A new chat right after answers 17 + 25 with nothing of the earlier chats |
| 9 | The model unloads (only when no chat model was loaded before the run and the GPUs are quiet) |

The suite's safety rules hold (see `E2E/live/README.md`): only SwarmUI's API is used, no setting is changed, every chat runs in
Ask mode, only the run's own chats are deleted.

## Runbook

Every command runs on the box. Nothing is written outside the SwarmUI tree, the extension's checkout and
`/mnt/model-storage`. Check `df -h /` first (at least 10 GB free) and that no one else is using the GPUs.

### 0. Look before changing anything

```bash
SWARM=$(dirname "$(dirname "$(readlink -f /proc/$(pgrep -f 'SwarmUI.dll' | head -1)/cwd)")")   # or set it by hand: the SwarmUI checkout
echo "$SWARM"; ls "$SWARM/Data/Backends.fds"
tr '\0' '\n' < /proc/$(pgrep -f 'SwarmUI.dll' | head -1)/environ | grep -E '^CUDA_(VISIBLE_DEVICES|DEVICE_ORDER)='   # which card is cuda:0
ps -o args= -p $(pgrep -f 'SwarmUI.dll' | head -1)                                                                 # how SwarmUI was started
grep -iA3 '^Paths:' "$SWARM/Data/Settings.fds"                                                                      # ModelRoot must reach /mnt/model-storage/Models
ls -la /mnt/model-storage/Models/llm/qwen4-35b-a3b-gguf/                                                            # the GGUF, and an mmproj-*.gguf for step 6
nvidia-smi --query-gpu=index,name,memory.used,memory.total,utilization.gpu --format=csv
git -C "$SWARM/src/Extensions/SwarmUI-LLMAssistant" status --short; git -C "$SWARM/src/Extensions/SwarmUI-LLMAssistant" rev-parse --abbrev-ref HEAD HEAD
node -v                                                                                                             # 22 or newer for the check
```

- The model root (`Paths.ModelRoot` in `Data/Settings.fds`, `;`-separated) must include `/mnt/model-storage/Models`, or the
  model is not listed. Do not change it for this run if it does not; say so.
- Step 6 needs an `mmproj-*.gguf` (a Qwen3-VL projector, `clip.projector_type = qwen3vl_merger`) in the model's folder, for
  example `mmproj-Qwen4-35B-A3B-BF16.gguf` from `AtomicChat/Qwen4-35B-A3B-Uncensored-GGUF`. Without one the step skips. Fetching
  it is a download that needs the owner's yes.
- With `CUDA_VISIBLE_DEVICES=1,0` the engine's `cuda:0` is physical GPU 1. GPU ordinal 0 below is whatever `cuda:0` is to
  SwarmUI; the 4090 should be it (the split puts the first layers on it). If `cuda:0` is the 3060, use `GPUDeviceId: 1`.
- No Node 22: stop here and ask; installing one (even under `/mnt/model-storage`) is the owner's call.

### 1. The extension with the Qwen4 fixes

The check itself runs from any checkout. The extension fixes on branch `fix/qwen4-e2e` (model sampling, reasoning effort, an
image question without tools) only take effect in the SwarmUI that runs them. With the extension's checkout clean:

```bash
EXT="$SWARM/src/Extensions/SwarmUI-LLMAssistant"
git -C "$EXT" rev-parse --abbrev-ref HEAD > /mnt/model-storage/scratch/qwen4-e2e-ext-branch.txt   # to restore in step 6
git -C "$EXT" rev-parse HEAD >> /mnt/model-storage/scratch/qwen4-e2e-ext-branch.txt
git -C "$EXT" fetch origin && git -C "$EXT" switch --detach origin/fix/qwen4-e2e
```

Then restart SwarmUI with the command `ps` showed (it rebuilds the extension, and restores the newest `HartsyInference`
package). Check the engine version it took:
`ls ~/.nuget/packages/hartsyinference.engine/ | sort -V | tail -1` (2.0.0-alpha.476 or later).

To run the check against the extension as it is (a baseline), skip this step: step 6 is then expected to fail with the
engine's "Qwen4 tool calls are not built on the image path" refusal.

### 2. Back up and add the backend

```bash
mkdir -p /mnt/model-storage/scratch/qwen4-e2e
cp -p "$SWARM/Data/Backends.fds" /mnt/model-storage/scratch/qwen4-e2e/Backends.fds.bak
URL=http://localhost:7801            # SwarmUI's address on the box
SID=$(curl -s -X POST "$URL/API/GetNewSession" -H 'Content-Type: application/json' -d '{}' | python3 -c 'import json,sys;print(json.load(sys.stdin)["session_id"])')
ID=$(curl -s -X POST "$URL/API/AddNewBackend" -H 'Content-Type: application/json' -d "{\"session_id\":\"$SID\",\"type_id\":\"llmassistant-hartsy-local\"}" | python3 -c 'import json,sys;print(json.load(sys.stdin)["id"])')
echo "$ID" > /mnt/model-storage/scratch/qwen4-e2e/backend-id.txt
curl -s -X POST "$URL/API/EditBackend" -H 'Content-Type: application/json' -d "{\"session_id\":\"$SID\",\"backend_id\":$ID,\"title\":\"Qwen4 local (e2e)\",\"raw_inp\":{\"settings\":{
  \"Device\":\"cuda\",\"GPUDeviceId\":0,\"VramMode\":\"Performance\",\"Placement\":\"auto\",\"LowVramQuant\":false,
  \"AlwaysFreeMemory\":false,\"EvictBelowGb\":0,\"ReuseConversationPrefix\":true,
  \"SamplingSource\":\"model\",\"ReasoningEffort\":\"default\",\"GraphDecode\":false,\"SpeculativeDecode\":false}}}"
```

That writes one new backend into `Data/Backends.fds`, type `llmassistant-hartsy-local`, with:

| Key | Value | Why |
|---|---|---|
| `Device` | `cuda` | |
| `GPUDeviceId` | `0` | the 4090 as SwarmUI sees it (see step 0) |
| `VramMode` | `Performance` | keeps the 38.5 GB model loaded between replies |
| `Placement` | `auto` | the engine's planner: too big for one card, so a split over every visible GPU with expert offload to RAM |
| `SamplingSource` | `model` | Qwen4's own sampling per thinking mode (needs step 1; ignored by an extension without it) |
| `ReasoningEffort` | `default` | the check sets Thinking per step; `high` makes Auto think too |
| `ReuseConversationPrefix` | `true` | later turns of a chat prefill only what is new |

Python here only parses JSON from the standard library; nothing is installed. `"python3"` can be replaced by `jq -r .session_id`.

### 3. Run the check

From a checkout of the extension on the RAID (the live one works too; `npm ci` puts `node_modules` inside it):

```bash
cd /mnt/model-storage/scratch && git clone https://github.com/HartsyAI/SwarmUI-LLMAssistant.git llma-e2e 2>/dev/null; cd llma-e2e
git fetch origin && git switch --detach origin/fix/qwen4-e2e && cd E2E && npm ci --no-audit --no-fund
export LLMA_LIVE_BASE_URL=http://localhost:7801
export LLMA_LIVE_MODEL=Qwen4-35B-A3B-Uncensored-AD-Q4_K_M.gguf
export LLMA_LIVE_MAX_TOKENS=250000 LLMA_LIVE_MAX_REQUESTS=40 LLMA_LIVE_TURN_TIMEOUT_S=900 LLMA_LIVE_IDLE_TIMEOUT_S=300
npx playwright test --config=live/playwright.config.ts 95-coding-agent 2>&1 | tee /mnt/model-storage/scratch/qwen4-e2e/run.log
cp ../.run/live/report.md /mnt/model-storage/scratch/qwen4-e2e/report.md
```

No browser is installed or used. The first reply loads the model (minutes: 38.5 GB from the RAID), so step 2's time to the first
text includes the load. The run deletes its chats and unloads the model at the end when it alone loaded it. Do not wrap it in a
time limit that kills it; the turn limit above bounds each reply.

`npm run test:live -- 95-coding-agent` runs the same; without the file name every live scenario runs (they need their own
settings, see `E2E/live/README.md`).

To use the code tools in step 4 instead of `swarm_docs`, switch `code_write` and `code_read` on in Settings > Tools first (a
settings change: put it back afterwards). The step writes one file, `llma_live_<run>.py`, in your default workspace and reverts it.

### 4. Restore

```bash
ID=$(cat /mnt/model-storage/scratch/qwen4-e2e/backend-id.txt)
curl -s -X POST "$URL/API/DeleteBackend" -H 'Content-Type: application/json' -d "{\"session_id\":\"$SID\",\"backend_id\":$ID}"
diff /mnt/model-storage/scratch/qwen4-e2e/Backends.fds.bak "$SWARM/Data/Backends.fds" && echo "Backends.fds restored"
```

If `diff` shows anything else, stop SwarmUI, `cp -p /mnt/model-storage/scratch/qwen4-e2e/Backends.fds.bak "$SWARM/Data/Backends.fds"`,
and start it again. Then put the extension back where step 1 found it:

```bash
git -C "$EXT" switch "$(sed -n 1p /mnt/model-storage/scratch/qwen4-e2e-ext-branch.txt)"   # or: git -C "$EXT" switch --detach <the SHA on line 2>
```

and restart SwarmUI once more. The report and log stay in `/mnt/model-storage/scratch/qwen4-e2e/`.

## Daily use, after the check

Keep the backend from step 2. In the chat, Thinking **On** (or Reasoning Effort `high` on the backend, which makes Auto think)
gives Qwen4's reasoning; **Off** answers at once. Settings > Generation: Max Tokens 4096 is short for a reasoning reply with
code, 16384 is a better start. The model reports a 1,048,576-token context from its header, so the chat never summarizes on
its own: set Context Window (`parameters.contextWindow`) to what the cards really hold for the conversation (not measured
yet; the engine's planner sizes the cache per request).

## Known limits (engine side)

- With Thinking unset (Auto) and no Reasoning Effort, the engine renders Qwen4 with thinking **off**; the model's own template and
  reference encoder default to thinking on (`high`).
- The image route takes no tools; the extension sends an image question without them (logged as a warning).
- The image route answers in one piece rather than token by token, so step 6's rate is not a decode rate, and Stop does not
  cut an image answer short.
- One image per message.
