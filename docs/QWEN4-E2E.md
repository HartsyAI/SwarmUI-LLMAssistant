# Qwen4-35B-A3B end to end: Linux box runbook

How to point the LLM Assistant at Qwen4-35B-A3B on the local engine, pinned to one named engine build, and run the coding-agent
check (`E2E/live/scenarios/95-coding-agent.spec.ts`) against it. Written for the RTX 4090 + RTX 3060 Linux box and
`/mnt/model-storage/Models/llm/qwen4-35b-a3b-gguf/Qwen4-35B-A3B-Uncensored-AD-Q4_K_M.gguf` (38.5 GB: it fits neither card nor both,
so the engine splits it over both cards and keeps part of the experts in RAM) with `mmproj-Qwen4-35B-A3B-Q8_0.gguf` beside it.

## How the extension reaches the model

In process. The backend type `llmassistant-hartsy-local` ("LLM: Local", `Backends/HartsyLocalLLMProvider.cs`) holds its own
HartsyInference engine and sends each request to `ITextService.StreamAsync` as a `TextRequest`. No HTTP server and no
`/v1/chat/completions` are involved; the HartsyInference image backend extension is a separate engine and does not serve chat.
The model list is every `*.gguf` under `<model root>/llm` (subfolders included), named by file name; an `mmproj-*.gguf` beside it
(any quantization, Q8_0 included, as long as `clip.projector_type` is the Qwen3-VL merger) is the vision sidecar.

## Which engine

**How the package resolves.** `SwarmUI-LLMAssistant.csproj` references the `HartsyInference` package at
`$(HartsyInferenceVersion)`, `*-*` by default: the newest version on **nuget.org**. `RestoreSources` is nuget.org alone and
`RestoreNoHttpCache` is on, so the floating version is looked up on nuget.org at every build, and a package that exists only in
`~/.nuget/packages` (such as a local `2.0.0-alpha.9102-krea-stack-local` pack) is never a candidate: the global packages folder is
a cache, not a source. No `nuget.config` is involved. SwarmUI builds the extension at start, so "newest on nuget.org when
SwarmUI last started" is what runs.

**How to pin one build.** Two MSBuild properties, which environment variables of the same name set for the build SwarmUI runs:

- `HartsyInferenceVersion`: an exact version in brackets, e.g. `[0.0.0-e2e.09695c72c]`;
- `HartsyInferenceFeed`: a folder of `.nupkg` files. It is added to the restore sources only with an exact version.

Pack the engine commit you want into that folder, with a version that sorts below every published one (prefix `0.0.0`), so the
local feed can never win a floating lookup anywhere it is used by mistake:

```bash
git clone https://github.com/HartsyAI/HartsyInference.git /mnt/model-storage/scratch/qwen4-e2e/engine
cd /mnt/model-storage/scratch/qwen4-e2e/engine && git checkout <engine commit>
SHORT=$(git rev-parse --short=9 HEAD)
dotnet pack HartsyInference.sln -c Release -o /mnt/model-storage/scratch/qwen4-e2e/feed -p:VersionPrefix=0.0.0 -p:VersionSuffix=e2e.$SHORT
```

Then start SwarmUI with `HartsyInferenceVersion="[0.0.0-e2e.$SHORT]" HartsyInferenceFeed=/mnt/model-storage/scratch/qwen4-e2e/feed`
in its environment (step 3 below). The pack builds every engine project (about 15 minutes on 8 cores); `.ptx` kernels come from
the checkout as they are.

**How to see what runs.** The engine assembly's informational version carries its commit (`2.0.0-alpha.476+e78b22b2…`,
`0.0.0-e2e.09695c72c+09695c72c35a…`). The local backend logs it at start,
`[LLMAssistant] Local LLM backend <id> runs HartsyInference.Engine <version+commit> on 'cuda'.`, and lists it with every model as
`metadata.engine` (`LLMAssistantGetModels`). The check's step 1 notes it, and fails when `LLMA_LIVE_EXPECT_ENGINE` (for example the
short commit) is set and not in it.

## What the check does

One test per step, each with its time, its rate and the usage it reported, in `E2E/.run/live/report.md`:

| Step | Checks |
|---|---|
| 1 | The model is in the list (family, context, vision, placement, engine version) |
| 2 | A plain reply streams; the model is then listed as loaded, with where the engine put it (`Split cuda:0 + cuda:1` and so on) |
| 3 | With Thinking on, the reasoning streams inside a think block and the answer after it, uncut |
| 4 | A coding task takes two or more tool calls with each result fed back: with the code tools on, `code_write` then `code_read` on a file of its own in the chat's workspace (reverted after); otherwise `swarm_docs` list then read |
| 5 | About 20,000 tokens of pasted C# with one fact in the middle; the prompt size and the time to the first text |
| 5b | The same paste in a chat with tools on, then a follow-up turn and a third turn with a forced `swarm_docs` round: turns 2 and 3 must reach their first output within 10% of turn 1's time (or 5 s). Skipped, naming the engine, when neither is faster, unless `LLMA_LIVE_EXPECT_PREFIX_REUSE=1` |
| 6 | An image question (red and blue halves) in a chat with tools on; skipped when the model is not listed with `vision` |
| 7 | Stop 20 chunks into a long reply: the turn ends as stopped within 15 s and the partial reply is saved |
| 8 | A new chat right after answers 17 + 25 with nothing of the earlier chats |
| 9 | The model unloads (only when no chat model was loaded before the run and the GPUs are quiet) |

The suite's safety rules hold (see `E2E/live/README.md`): only SwarmUI's API is used, no setting is changed, every chat runs in
Ask mode, only the run's own chats are deleted.

## Runbook

Every command runs on the box. Nothing is written outside the SwarmUI tree, the extension's checkout and `/mnt/model-storage`.
Check `df -h /` first (at least 10 GB free) and that no one else is using the GPUs.

### 0. Look before changing anything

```bash
PORT=7801
PID=$(ss -ltnpH "sport = :$PORT" | sed -n 's/.*pid=\([0-9]*\).*/\1/p' | head -1)                  # the process listening on SwarmUI's port
[ -n "$PID" ] || PID=$(pgrep -f 'live_release/SwarmUI' | head -1)                                   # or by its binary
SWARM=$(readlink -f /proc/$PID/cwd); echo "pid $PID, SwarmUI root $SWARM"; ls "$SWARM/Data/Backends.fds"
ps -o args= -p $PID                                                                                  # how it was started (./src/bin/live_release/SwarmUI ...)
ADDR=$(ss -ltnH "sport = :$PORT" | awk '{print $4}' | head -1); echo "listens on $ADDR"              # e.g. 192.168.10.188:7801 or 0.0.0.0:7801
case "$ADDR" in 0.0.0.0:*|\*:*|\[::\]:*) URL=http://127.0.0.1:$PORT ;; *) URL=http://$ADDR ;; esac; echo "URL=$URL"
curl -s -o /dev/null -w '%{http_code}\n' "$URL/"                                                     # 200
tr '\0' '\n' < /proc/$PID/environ | grep -E '^CUDA_(VISIBLE_DEVICES|DEVICE_ORDER)=' || echo "no CUDA ordering variables"
grep -A3 '^Paths:' "$SWARM/Data/Settings.fds"                                                         # ModelRoot must reach /mnt/model-storage/Models
ls -la /mnt/model-storage/Models/llm/qwen4-35b-a3b-gguf/                                             # the GGUF and mmproj-Qwen4-35B-A3B-Q8_0.gguf
nvidia-smi --query-gpu=index,name,memory.used,memory.total,utilization.gpu --format=csv
EXT="$SWARM/src/Extensions/SwarmUI-LLMAssistant"; git -C "$EXT" status --short; git -C "$EXT" rev-parse --abbrev-ref HEAD HEAD
ls ~/.nuget/packages/hartsyinference.engine/                                                         # what is cached; see "Which engine" for why it does not matter
```

**Which `GPUDeviceId` is the 4090.** `nvidia-smi` numbers cards in PCI order; CUDA (and so the engine) numbers them fastest
first unless `CUDA_DEVICE_ORDER=PCI_BUS_ID` is set, so nvidia-smi's index 0 (the 3060 on the box) is not necessarily the
engine's `cuda:0`. Ask the engine instead, through SwarmUI (session as in step 2):

```bash
curl -s -X POST "$URL/API/ListBackendTypes" -H 'Content-Type: application/json' -d "{\"session_id\":\"$SID\"}" \
  | python3 -c 'import json,sys
for t in json.load(sys.stdin)["list"]:
    if t["id"]=="llmassistant-hartsy-local":
        for s in t["settings"]:
            if s["name"]=="GPUDeviceId": print(list(zip(s["values"], s["value_names"])))'
```

That is the backend card's GPU list, read from the engine's own device probe: use the number listed against the 4090. With
**Placement** `auto` the planner splits over every visible GPU anyway; `GPUDeviceId` decides which card holds the first layers.

Without Node 22 on the box (`node -v`), the check runs from a PC that has it, through an SSH tunnel to the box:
`ssh -N -L 7801:<ADDR> <box>` and `LLMA_LIVE_BASE_URL=http://localhost:7801` on the PC. A portable Node needs no install either:
`curl -sSL https://nodejs.org/dist/v22.12.0/node-v22.12.0-linux-x64.tar.xz | tar -xJ -C /mnt/model-storage/scratch/` and
`PATH=/mnt/model-storage/scratch/node-v22.12.0-linux-x64/bin:$PATH` (the owner's call). Porting the check to Python's standard
library is not small: it has no WebSocket client, and the suite's guard, budget, state and clean-up modules would all need porting.

### 1. The extension and the engine

The fixes on branch `fix/qwen4-e2e` (model sampling, reasoning effort, an image question without tools, the engine pin and its
version in the model list) only take effect in the SwarmUI that runs them. With the extension's checkout clean:

```bash
mkdir -p /mnt/model-storage/scratch/qwen4-e2e
git -C "$EXT" rev-parse --abbrev-ref HEAD HEAD > /mnt/model-storage/scratch/qwen4-e2e/ext-was.txt   # to restore in step 5
git -C "$EXT" fetch origin && git -C "$EXT" switch --detach origin/fix/qwen4-e2e
```

Pack the engine as in "Which engine" (or skip the pin and take the newest published package).

### 2. Back up and add the backend

```bash
cp -p "$SWARM/Data/Backends.fds" /mnt/model-storage/scratch/qwen4-e2e/Backends.fds.bak
SID=$(curl -s -X POST "$URL/API/GetNewSession" -H 'Content-Type: application/json' -d '{}' | python3 -c 'import json,sys;print(json.load(sys.stdin)["session_id"])')
ID=$(curl -s -X POST "$URL/API/AddNewBackend" -H 'Content-Type: application/json' -d "{\"session_id\":\"$SID\",\"type_id\":\"llmassistant-hartsy-local\"}" | python3 -c 'import json,sys;print(json.load(sys.stdin)["id"])')
echo "$ID" > /mnt/model-storage/scratch/qwen4-e2e/backend-id.txt
GPU=<the 4090's number from step 0>
curl -s -X POST "$URL/API/EditBackend" -H 'Content-Type: application/json' -d "{\"session_id\":\"$SID\",\"backend_id\":$ID,\"title\":\"Qwen4 local (e2e)\",\"raw_inp\":{\"settings\":{
  \"Device\":\"cuda\",\"GPUDeviceId\":$GPU,\"VramMode\":\"Performance\",\"Placement\":\"auto\",\"LowVramQuant\":false,
  \"AlwaysFreeMemory\":false,\"EvictBelowGb\":0,\"ReuseConversationPrefix\":true,
  \"SamplingSource\":\"model\",\"ReasoningEffort\":\"default\",\"ChatTitles\":\"first-message\",\"GraphDecode\":false,\"SpeculativeDecode\":false}}}"
```

That writes one new backend into `Data/Backends.fds`, type `llmassistant-hartsy-local`, with:

| Key | Value | Why |
|---|---|---|
| `Device` | `cuda` | |
| `GPUDeviceId` | the 4090's number | from the check in step 0, not from nvidia-smi |
| `VramMode` | `Performance` | keeps the 38.5 GB model loaded between replies |
| `Placement` | `auto` | the planner: too big for one card, so a split over every visible GPU with expert offload to RAM |
| `SamplingSource` | `model` | Qwen4's own sampling per thinking mode |
| `ReasoningEffort` | `default` | the check sets Thinking per step; `high` makes Auto think too |
| `ReuseConversationPrefix` | `true` | later turns of a chat prefill only what is new |
| `ChatTitles` | `first-message` | the default: a new chat is named from its first message, so no title request evicts the conversation the engine holds |

`python3` only parses JSON with its standard library; `jq -r .session_id` does the same.

### 3. Restart SwarmUI on the pinned engine

Stop SwarmUI and start it the way `ps` showed, from `$SWARM`, with the pin in its environment:

```bash
cd "$SWARM" && HartsyInferenceVersion="[0.0.0-e2e.$SHORT]" HartsyInferenceFeed=/mnt/model-storage/scratch/qwen4-e2e/feed \
  ./src/bin/live_release/SwarmUI <the arguments ps showed>
grep -h "runs HartsyInference.Engine" "$SWARM/Logs/"* 2>/dev/null | tail -1     # or the console: the version and commit it loaded
```

### 4. Run the check

```bash
cd "$EXT/E2E" && npm ci --no-audit --no-fund          # node_modules stays inside the checkout
export LLMA_LIVE_BASE_URL=$URL LLMA_LIVE_MODEL=Qwen4-35B-A3B-Uncensored-AD-Q4_K_M.gguf LLMA_LIVE_EXPECT_ENGINE=$SHORT
export LLMA_LIVE_EXPECT_PREFIX_REUSE=1          # with an engine that keeps a conversation's state (HartsyInference #1786 and later)
export LLMA_LIVE_MAX_TOKENS=300000 LLMA_LIVE_MAX_REQUESTS=40 LLMA_LIVE_TURN_TIMEOUT_S=900 LLMA_LIVE_IDLE_TIMEOUT_S=300
npx playwright test --config=live/playwright.config.ts 95-coding-agent 2>&1 | tee /mnt/model-storage/scratch/qwen4-e2e/run.log
cp ../.run/live/report.md /mnt/model-storage/scratch/qwen4-e2e/report.md
```

No browser is installed or used. The first reply loads the model (minutes from the RAID), so step 2's time to the first text
includes the load. To use the code tools in step 4 instead of `swarm_docs`, switch `code_write` and `code_read` on in
Settings > Tools first (a settings change: put it back afterwards). The step writes `llma_live_<run>.py` in your default workspace
and reverts it. `.run/` and `node_modules/` are gitignored.

### 5. Restore

```bash
curl -s -X POST "$URL/API/DeleteBackend" -H 'Content-Type: application/json' -d "{\"session_id\":\"$SID\",\"backend_id\":$(cat /mnt/model-storage/scratch/qwen4-e2e/backend-id.txt)}"
diff /mnt/model-storage/scratch/qwen4-e2e/Backends.fds.bak "$SWARM/Data/Backends.fds" && echo "Backends.fds restored"
git -C "$EXT" switch "$(sed -n 1p /mnt/model-storage/scratch/qwen4-e2e/ext-was.txt)"   # or --detach <line 2>
```

If `diff` shows anything else, stop SwarmUI and copy the backup back. Restart SwarmUI the way it was started, without the two
`HartsyInference*` variables, so it floats to nuget.org again.

## Daily use, after the check

Keep the backend from step 2. Thinking **On** (or Reasoning Effort `high` on the backend, which makes Auto think) gives Qwen4's
reasoning; **Off** answers at once. Settings > Generation: Max Tokens 4096 is short for a reasoning reply with code, 16384 is a
better start. The model reports a 1,048,576-token context from its header, so the chat never summarizes on its own: set Context
Window (`parameters.contextWindow`) to what the cards hold for the conversation.

To keep follow-up turns fast, a chat's prompt must start the same way every turn and nothing else may use the model in between. The
extension keeps a chat's instruction fixed (its notes block and date are pinned until the notes change), replays tool results exactly
as the model read them, and names a new chat from its first message. Requests it still sends to the same model between turns: memory
extraction (Settings > Memory, off by default; point it at another model to keep it off the chat's), compaction (only near the
context window), the caption and fuse tools (only when the model calls them), and any other chat or session using the same model.

## What a real run showed (RTX A40 pod, engine 09695c72c pinned, 2026-12-10)

All nine steps passed on one 48 GB A40 (the model fitted one card: "Fits cuda: needs 24.8 GB of 44.1 GB free"; the box's split
with offload was not exercised). Load about 20 s from local disk; short turns: first text after 1.1 to 1.8 s, 45 to 50 tokens/s
over 600 to 700-token replies; the 19,034-token turn: first text after 120 s (about 160 prompt tokens/s), and its second turn
re-prefilled all 19,063 tokens (0 reused, 118 s), so Reuse Chat Memory does nothing for Qwen4 yet. Tool rounds re-prefill too
(step 4: three rounds, 80 s to the first text).

With the engine of #1786 (c785f2c15, A40, 2026-12-11) all ten steps passed with `LLMA_LIVE_EXPECT_PREFIX_REUSE=1`: the 23,458-token
turn took 23.5 s to its first text, its follow-up 0.46 s (23,462 of 23,492 tokens reused), and a follow-up with a tool round 1.14 s
(47,049 of 47,344 reused over its two rounds).

## Known limits (engine side)

- A forced tool (the chat's tool picker) is written into the system turn, so that turn reuses nothing and replaces the conversation
  the engine held.
- After an unload the SwarmUI process still holds 7 to 9 GB, which with the load guard's 1.15× headroom refused a reload in a 50 GB
  container until SwarmUI was restarted.

- Before HartsyInference #1786 the engine kept no conversation prefix for `qwen4exp` (`PrefixCacheScope.TryKey` refused every slot with an
  SSM pipeline), so every turn and every tool round prefilled the whole conversation. From #1786 it keeps the state of one conversation
  per loaded model: any other request to the same model in between (another chat, a title, memory extraction, a caption tool) evicts it,
  and the chat's next turn prefills everything again.
- The host-RAM guard before a load counts the model file's own page cache as used where SwarmUI runs in a memory-limited cgroup:
  after one load and unload in a 50 GB container, the reload was refused ("9.2 GB free, need ~42.2 GB") until the file's cache
  was dropped. Check `cat /sys/fs/cgroup/memory.max` on the box; a reload refused this way clears after
  `python3 -c 'import os; fd=os.open("<the .gguf>", os.O_RDONLY); os.posix_fadvise(fd, 0, 0, os.POSIX_FADV_DONTNEED)'`.

- With Thinking unset (Auto) and no Reasoning Effort, the engine renders Qwen4 with thinking **off**; the model's own template and
  reference encoder default to thinking on (`high`).
- The image route takes no tools (the extension sends an image question without them, logged as a warning), takes one image per
  message, and answers in one piece rather than token by token, so Stop does not cut an image answer short.
