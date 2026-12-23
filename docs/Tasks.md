# Tasks

Tasks run on the SwarmUI server, even with the browser closed. Keep SwarmUI running and the chosen model or service available. Existing schedules appear in **Tasks** with their IDs, times and run chats intact. No migration is required.

Background work uses SwarmUI’s internal session for the task owner. Image batch triggers ignore generations from internal sessions to prevent recursive runs.

Starting SwarmUI with `--no_persist` disables task and schedule changes and runs. You can still view saved schedules and preview rules. Restart without this flag to resume scheduling.

## Start with a task

Open **Tasks** in the LLM Assistant sidebar or **Settings → Tasks**.

1. Choose **+ New task** for a prompt and timer, or **Use template…** for a workspace review, quiet roleplay scene, image batch notification or daily briefing. Templates start off.
2. Choose the assistant, model, tools and approval mode. For more control, select **When → Advanced · triggers and rules**. Pick a conversation or workspace if needed.
3. Use **Show the next runs** for timers or **Test conditions** for advanced rules. Testing uses sample facts and makes no model or tool calls. Check **On** and **Save** when ready.
4. **Run now** performs real actions, including on an individually switched-off task. It leaves the next scheduled time alone. **Pause all** blocks manual and automatic starts for your account.

The manager needs `llm_schedules`, running tasks needs `llm_chat`, linking a conversation needs `llm_threads` and workspace access needs `llm_code_mode`. Tool permissions still apply. Each user can have 20 tasks and schedules combined.

## Ask an assistant to schedule work

In **Settings → Tools**, enable **Create a task** (`task_create`). Add it to the assistant's tool list in **Settings → Assistants**. Use a tool-capable model, enable tool calling in the chat and ensure you have `llm_tool_schedules` as well as `llm_schedules`.

> Every 30 minutes check this project's Git status. Summarize changes since the last check and stop after 12 checks. Activate it.

In a code chat with a Git workspace and `code_git` available, the assistant could call `task_create` with these arguments.

```json
{
  "title": "Workspace updates",
  "everyMinutes": 30,
  "prompt": "Check Git status. Summarize changes since the previous check.",
  "tools": ["code_git"],
  "approvalMode": "plan",
  "task": { "mode": "persistent", "policy": { "maxRuns": 12 } },
  "activate": true
}
```

The first timed run is due in 30 minutes. Use **Run now** for an immediate check. Verify **Activated** or **Saved off** on the chat card and choose **Open** to inspect the saved task. The older `schedule_create` tool always creates a paused draft.

By default, chat asks before activation. For trusted chats, enable **Allow immediate task activation in Auto mode** under **Tasks** and select **Auto** in the chat. This personal switch allows a first tool call on a direct user turn in an ordinary interactive chat. Code chats and chats with workspace tools still ask for confirmation, including the Git example above. Earlier tool calls, attached documents, media or session reports can also require confirmation. **Plan** refuses creation. A task inherits the chat's assistant, model and workspace and cannot request looser approvals or extra tools.

Enable additional tools as needed. `task_list`, `task_get`, `task_history` and `task_state` inspect tasks. Pass both `key` and `value` to update a variable. `task_pause` and `task_cancel` pause or delete. Model calls to `task_update`, `task_resume` and `task_run` require confirmation. A supplied `task` object replaces the advanced settings on update.

Only the originating chat and assistant can manage their own tasks. Editing the definition in the manager transfers control to you. Toggling it on or off preserves chat access. Configure external sources, task dependencies and shared variable writes yourself in the editor.

## Choose the context

| Mode | Behavior |
|---|---|
| Independent | Each assistant run starts a fresh session. Include the instructions it needs. |
| Persistent | Reuses a dedicated session for continuity. Changing the task definition or assistant can start a new session. |
| Linked conversation | Uses the selected conversation's active branch. Only the final reply is added there. Busy chats and changed branches can skip or cancel a reply. |
| Silent | Runs deterministic actions without an assistant, AI conditions or tool calls. |

For roleplay, try **Continue a quiet scene**. Select the character's chat, choose **In character** and set inactivity to 20 minutes. To leave player decisions alone, add an IF checking `state.waitingForPlayer` equals `true` with **Skip**, then ELSE **Run assistant**. Initialize the variable to `false` under **History and state** before enabling. A missing fact would otherwise stop evaluation.

## Triggers and rules

Up to eight triggers can start the same task. The scheduler checks about every 10 seconds. It skips overlapping runs. After downtime it makes up at most one missed timer within six hours. Live events use a bounded queue and may be lost during downtime or overload.

Live message, reply, batch, session, task and state events wait in a per-user, in-memory queue of up to 128 events. Each scheduler pass takes up to 32; new events can be dropped when the queue is full. After a restart, events can also be missed before the first scheduler pass restores subscriptions. Pausing all tasks, disabling all advanced tasks, or losing `llm_schedules` or `llm_chat` removes the queue and discards events still waiting in it. Some linked-chat events are skipped if a newer message supersedes them.

Workspace triggers use a different mechanism: the scheduler polls a Git workspace and compares its saved snapshot with the current one. Changes between polls can coalesce, and the snapshot is updated before a run is attempted, so a skipped run does not retry that same change automatically. The authenticated external-event API attempts the selected task directly and reports whether it started; it does not put the request in the live-event queue.

| Trigger | Details |
|---|---|
| Timer | `every` uses `everyMinutes` from 5 to 43,200. `at` uses a single ISO timestamp. `cron` uses five fields and an IANA timezone, e.g. `0 9 * * 1-5` in `Europe/Paris`. Clocks skipping a local time skip that occurrence. Repeated local times run once. Multiple timers within five minutes coalesce. |
| Inactivity | `idle` with `minutes` watches a selected chat. Each interval fires once per ordinary conversation turn. |
| Event | `message`, `reply`, `batch`, `session`, `task`, `state`, `workspace` or `external`. Set a source ID to narrow delivery where applicable. Workspace monitoring polls the selected Git workspace for changes after an initial snapshot. |
| Manual | Use **Run now** or a direct trigger action from another task. |

Branches run in order. The first matching IF or ELSE IF wins. An optional final ELSE omits `when`. No match skips the run. Without branches the task runs the default prompt.

- Compare `event.kind`, `event.sourceId`, `event.text`, `event.count` or `event.status` when available. Other facts include `time.hour` (0–23), `run.count` before this run, `run.failures`, `run.status`, `workspace.changed` and variables under `state`, `chat` or `assistant`.
- Combine conditions with `all`, `any` and `not`. Use `eq`, `ne`, numeric `lt`, `lte`, `gt`, `gte`, case-insensitive `contains` or `matches` (whole-text glob with `*` and `?`). Use `exists` before reading optional facts. Missing or incompatible values stop evaluation without choosing ELSE. Quote numeric text in the editor to distinguish `"3"` from `3`.
- An AI question such as `{"ai":"Is this a new issue?"}` asks the model for a boolean when reached. Invalid output fails the run. Simulate it with `{"ai":{"Is this a new issue?":true}}` under **Sample facts**.
- Each of up to 12 branches can have 1–12 ordered actions. Notify, request approval, set or increment variables, call an allowed tool or trigger another task. **Run assistant**, **Skip**, **Pause**, **Complete** and **Defer** end a branch. Deferral schedules another evaluation. Earlier actions can already have taken effect if a later action fails.

Variable keys use 1–64 ASCII letters, digits, underscores or dashes. Store text, numbers or booleans. Each scope holds up to 128 keys and 16,384 serialized characters. Chat and assistant variables are shared across tasks bound to that chat or assistant. Only shared variables explicitly referenced by rules you configure are passed to the model. Keep credentials out of variables, prompts and external events.

## Integrate an external event

Use the authenticated SwarmUI API. POST JSON to `/API/LLMAssistantSaveSchedule` with your session ID and a definition like this.

```json
{
  "session_id": "YOUR_SESSION_ID",
  "schedule": {
    "title": "Build alerts",
    "enabled": true,
    "toolIds": [],
    "task": {
      "mode": "silent",
      "triggers": [{ "kind": "event", "event": "external", "sourceId": "ci" }],
      "branches": [
        {
          "when": { "field": "event.status", "op": "eq", "value": "failed" },
          "actions": [
            { "kind": "increment", "key": "failedBuilds", "value": 1 },
            { "kind": "notify", "text": "Build failed. Check CI." }
          ]
        }
      ]
    }
  }
}
```

Use the returned `id` in a POST to `/API/LLMAssistantRunSchedule`.

```json
{
  "session_id": "YOUR_SESSION_ID",
  "scheduleId": "RETURNED_ID",
  "event": { "sourceId": "ci", "status": "failed", "text": "Build 418", "count": 1 }
}
```

Check `started` and any `reason`. Omitting `event` requests a manual run. The caller needs a valid user session. Keep session credentials on a trusted server. Use `LLMAssistantGetSchedules` to read results or `LLMAssistantPreviewSchedule` with `schedule` and `facts` to test a branch.

## Limits and troubleshooting

- **History and state** shows up to 50 recent entries, including selected branches, notifications, skips and errors. The schedule chat retains up to six recent run sessions, subject to session limits. Deleting a task leaves its chats.
- Choose **Needs approval** for pending decisions. Explicit approval actions appear in Tasks. Open a run to answer a tool request. The default approval wait is 15 minutes. **Ask** prompts before tool changes, **Plan** restricts tools to reads and **Auto** can act unattended. Grant only required tools. Task runs cannot use task, schedule or session management tools.
- Under **Limits**, set `maxRuns`, `maxRunsPerDay` (default 1,440), `timeoutSeconds` (default 1,800), `cooldownMinutes`, `maxFailures` (default five consecutive failures) and `expiresAt`. Limits apply to manual starts too. Started evaluations count even when a rule skips its actions.
- For paid models, set prices under **Usage** before setting `maxCostPerDay`. The task reserves estimated model cost before requests, then reconciles provider usage when available. Missing usage can leave a reservation in place. `maxTokens` limits generated tokens across model calls in one run. Daily limits reset on UTC days. Prices and token estimates can differ from provider billing, and separately billed services such as tools or image generation can cost extra. Use provider spending controls as well.
