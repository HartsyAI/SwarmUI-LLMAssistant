/** Edits a private copy. Only a successful Save changes a task. */
class LLMATaskEditor {
    constructor(manager, schedule) {
        this.manager = manager;
        this.data = manager.data;
        this.root = document.getElementById('llma-task-advanced');
        this.task = structuredClone(schedule.task || { mode: 'independent' });
        this.original = schedule.task;
        this.task.triggers ??= [schedule.trigger];
        this.task.branches ??= [];
        this.task.policy ??= {};
        this.toolIds = schedule.toolIds || [];
        this.threads = [['', translate('No chat')], ...(this.data.threads || []).map(t => [t.id, t.title || t.id])];
        this.references = manager.items.filter(t => t.id != schedule.id && t.task).map(t => [t.id, t.title]);
        this.isolationChoice = 'isolated';
    }

    /** Only switch to the compact timer form if that can represent the entire saved definition. */
    static requiresAdvanced(task) {
        return !!task && (task.mode != 'independent' || task.triggers?.length != 1 || !['cron', 'at', 'every'].includes(task.triggers[0].kind)
            || Object.keys(task).some(key => key != 'mode' && key != 'triggers'));
    }

    /** Only new tasks tied to an eligible single-folder project can default to isolation. */
    canChooseIsolation() {
        if (this.manager.editing || !this.task.workspace || !this.task.threadId) return false;
        let thread = this.data.threads?.find(t => t.id == this.task.threadId);
        return !!thread?.canIsolateRepository && thread.workspace == this.task.workspace;
    }

    /** Starting points are off until reviewed. No hidden tool grants. */
    static template(kind, data) {
        let examples = {
            code: {
                title: translate('Review workspace changes'), approvalMode: 'plan',
                prompt: translate('Review the latest changes in this workspace and flag concrete risks.'),
                toolIds: (data.codeTools || []).filter(t => ['code_git', 'code_read', 'code_glob'].includes(t.id)).map(t => t.id),
                task: { mode: 'independent', workspace: data.workspaces?.[0]?.id, triggers: [{ kind: 'event', event: 'workspace' }] },
            },
            scene: {
                title: translate('Continue a quiet scene'),
                prompt: translate('Add one line of dialogue in character. Leave the player’s choices to them.'),
                task: { mode: 'linked', threadId: LLMAState.activeThreadId || '', inCharacter: true, triggers: [{ kind: 'idle', minutes: 20 }] },
            },
            batch: {
                title: translate('Announce image batches'),
                task: { mode: 'silent', triggers: [{ kind: 'event', event: 'batch' }], branches: [
                    { when: { field: 'event.count', op: 'gt', value: 0 }, actions: [{ kind: 'notify', text: translate('Your images are ready.') }] },
                    { actions: [{ kind: 'skip' }] },
                ] },
            },
            daily: {
                title: translate('Daily briefing'), prompt: translate('Review our latest progress and suggest the next priority.'),
                task: { mode: 'persistent', triggers: [{ kind: 'cron', cron: '0 9 * * *' }] },
            },
        };
        return { enabled: false, ...examples[kind] };
    }

    /** Unquoted words are text. Quoting a number or boolean keeps it as text. */
    static scalar(text) {
        try {
            let parsed = JSON.parse(text);
            if (['number', 'string', 'boolean'].includes(typeof parsed)) {
                return parsed;
            }
        }
        catch {
            // Plain text.
        }
        return text;
    }

    /** Shared, accessible controls. User content is assigned as values or text, never HTML. */
    control(row, label, input) {
        let wrap = document.createElement('label');
        wrap.textContent = translate(label);
        input.setAttribute('aria-label', wrap.textContent);
        wrap.appendChild(input);
        row.appendChild(wrap);
        return input;
    }

    /** A select keeps a saved but unavailable item visible so editing never substitutes a different target. */
    select(row, label, choices, value, change) {
        let select = document.createElement('select');
        select.className = 'form-select form-select-sm';
        for (let [key, name] of Array.isArray(choices) ? choices : Object.entries(choices)) {
            select.add(new Option(Array.isArray(choices) ? name : translate(name), key));
        }
        if (value && ![...select.options].some(o => o.value == value)) {
            select.add(new Option(value + ' (' + translate('unavailable') + ')', value));
        }
        select.value = value || '';
        select.addEventListener('change', () => change(select.value));
        return this.control(row, label, select);
    }

    /** Fields update the draft on each keystroke. Invalid JSON stays editable and is checked before submission. */
    input(row, label, obj, key, type = 'text') {
        let input = document.createElement(['prompt', 'json'].includes(type) ? 'textarea' : 'input');
        if (input.tagName == 'INPUT') {
            input.type = type == 'date' ? 'datetime-local' : type == 'number' ? 'number' : 'text';
        }
        input.className = 'form-control form-control-sm';
        let value = obj[key] ?? '';
        if (type == 'date') {
            value = this.manager.localInputValue(value).replace(' ', 'T');
        }
        if ((type == 'json' && typeof value == 'object') || (type == 'scalar' && LLMATaskEditor.scalar(String(value)) !== value)) {
            value = JSON.stringify(value);
        }
        input.value = value;
        input.addEventListener('input', () => {
            let text = input.value;
            if (!text && ['number', 'date'].includes(type)) {
                delete obj[key];
            }
            else if (type == 'date') {
                obj[key] = new Date(text).toISOString();
            }
            else {
                obj[key] = type == 'number' ? Number(text) : type == 'scalar' ? LLMATaskEditor.scalar(text) : text;
            }
        });
        return this.control(row, label, input);
    }

    /** Button for structural edits. Redraw only when the set of fields changes. */
    button(row, label, action, disabled = false) {
        let button = document.createElement('button');
        button.type = 'button';
        button.className = 'basic-button';
        button.textContent = translate(label);
        button.disabled = disabled;
        button.addEventListener('click', () => {
            action();
            this.draw();
        });
        row.appendChild(button);
    }

    /** A flex row of fields that stack on small screens. */
    row(parent) {
        return parent.appendChild(createDiv(null, 'llma-task-row'));
    }

    /** Section heading and hint. */
    section(title, hint) {
        let section = createDiv(null, 'llma-task-section');
        section.appendChild(createDiv(null, 'fw-semibold', escapeHtml(translate(title))));
        section.appendChild(createDiv(null, 'small', escapeHtml(translate(hint))));
        this.root.appendChild(section);
        return section;
    }

    /** Switches between the legacy time form and the advanced controls. */
    show(advanced) {
        document.getElementById('llma-sched-preview-out').textContent = '';
        document.getElementById('llma-sched-preview').textContent = advanced ? translate('Test conditions') : translate('Show the next runs');
        this.root.hidden = !advanced;
        this.visible = advanced;
        if (advanced && !this.initialized) {
            this.draw();
            this.initialized = true;
        }
        this.drawTools();
    }

    /** Only checked tools are saved. */
    selectedTools() {
        return [...document.querySelectorAll('#llma-task-tools input:checked')].map(input => input.value);
    }

    /** Recompute the tools after an assistant or workspace change. */
    drawTools() {
        let container = document.getElementById('llma-task-tools');
        let assistant = document.getElementById('llma-sched-assistant').value;
        let tools = this.data.toolsByAssistant?.[assistant] || this.data.toolChoices || [];
        if (this.visible && this.task.workspace) {
            tools = [...tools, ...(this.data.codeTools || [])];
        }
        if (this.visible && this.task.mode == 'silent') {
            tools = [];
        }
        this.tools = [...new Map(tools.map(t => [t.id, t])).values()];
        container.replaceChildren();
        if (this.tools.length) {
            let details = document.createElement('details');
            details.className = 'llma-task-section';
            let summary = document.createElement('summary');
            details.appendChild(summary);
            let row = this.row(details);
            let update = () => summary.textContent = translate('Allowed tools') + ' · ' + this.selectedTools().length + ' / ' + this.tools.length;
            for (let tool of this.tools) {
                let label = document.createElement('label');
                let box = document.createElement('input');
                box.type = 'checkbox';
                box.value = tool.id;
                box.checked = this.toolIds.includes(tool.id);
                box.addEventListener('change', () => {
                    this.toolIds = this.selectedTools();
                    update();
                    if (this.visible) {
                        this.drawBranches();
                    }
                });
                label.append(box, ' ' + (tool.name || tool.id));
                row.appendChild(label);
            }
            container.appendChild(details);
            update();
        }
        if (this.visible) {
            this.drawBranches();
        }
    }

    /** Keep the test inputs across structural edits. */
    draw() {
        this.root.replaceChildren();
        let fields = document.createElement('datalist');
        fields.id = 'llma-task-fields';
        for (let field of ['event.kind', 'event.text', 'event.count', 'event.status', 'event.sourceId', 'time.hour', 'run.count', 'run.failures', 'run.status', 'workspace.changed', 'workspace.count', 'state.count', 'chat.count', 'assistant.count']) {
            fields.appendChild(new Option(field, field));
        }
        this.root.appendChild(fields);
        let task = this.task;
        let context = this.section('Context', 'Independent runs start fresh. Persistent runs keep a dedicated chat. Linked replies go to a selected chat. Silent actions use no model.');
        let row = this.row(context);
        this.select(row, 'Mode', { independent: 'Independent', persistent: 'Persistent', linked: 'Linked conversation', silent: 'Silent' }, task.mode, mode => {
            task.mode = mode;
            this.drawTools();
        }).id = 'llma-task-mode';
        this.select(row, 'Chat', this.threads, task.threadId, id => {
            task.threadId = id;
            this.draw();
        });
        let workspaces = (this.data.workspaces || []).map(w => [w.id, w.name || w.label || w.id]);
        this.select(row, 'Workspace', [['', translate('No workspace')], ...workspaces], task.workspace, id => {
            task.workspace = id;
            this.draw();
            this.drawTools();
        });
        this.select(row, 'Response', { normal: 'Standard', role: 'In character' }, task.inCharacter ? 'role' : 'normal', type => task.inCharacter = type == 'role');
        if (this.canChooseIsolation()) {
            this.select(this.row(context), 'Task repository', { isolated: 'Separate task worktree (recommended)', shared: 'Share this chat’s repository' },
                this.isolationChoice, choice => { this.isolationChoice = choice; this.draw(); }).id = 'llma-task-isolation';
        }
        let enabled = document.getElementById('llma-sched-enabled');
        if (enabled && !this.manager.editing) {
            enabled.disabled = this.canChooseIsolation() && this.isolationChoice == 'isolated';
            if (enabled.disabled) enabled.checked = false;
        }
        let worktreeNote = document.createElement('p');
        worktreeNote.className = 'small text-muted mt-2';
        worktreeNote.textContent = translate(this.canChooseIsolation()
            ? 'A separate worktree starts from a committed revision. The task is saved off so you can review its folders and create the worktree before enabling it.'
            : 'A task uses its selected chat’s folders unless you isolate its repository after saving. Other project folders remain shared.');
        context.appendChild(worktreeNote);
        let triggers = this.section('When', 'Any of these triggers can start the task. Date and time use this browser’s local time. Cron uses the time zone above.');
        for (let trigger of task.triggers) {
            this.drawTrigger(this.row(triggers), trigger);
        }
        this.button(this.row(triggers), '+ Trigger', () => task.triggers.push({ kind: 'event', event: 'message' }), task.triggers.length >= 8);
        this.branches = this.section('Conditions and actions', 'The first matching branch runs. With no branches the assistant runs the default prompt. Quote numeric text to keep it as text.');
        this.drawBranches();
        let policy = this.section('Limits', 'Leave fields empty to use server defaults. Set model prices in Usage before adding a daily cost limit.');
        let limits = this.row(policy);
        for (let [key, label] of Object.entries({maxRunsPerDay: 'Runs per day', maxRuns: 'Total runs', maxTokens: 'Output tokens per run', maxCostPerDay: 'Daily cost', timeoutSeconds: 'Timeout (seconds)', cooldownMinutes: 'Cooldown (minutes)', maxFailures: 'Failure limit'})) {
            this.input(limits, label, task.policy, key, 'number');
        }
        this.input(limits, 'Expires', task.policy, 'expiresAt', 'date');
        let test = this.section('Simulation', 'Provide sample facts as JSON. Test conditions only previews the branch, without performing its actions. For AI conditions use {"ai":{"your question":true}}.');
        this.facts ??= { sample: JSON.stringify({ event: { kind: this.firstEvent(), count: 1 }, state: this.manager.editing?.state || {} }) };
        this.input(this.row(test), 'Sample facts', this.facts, 'sample', 'json').id = 'llma-task-facts';
    }

    /** A time, event, inactivity or manual trigger. */
    drawTrigger(row, trigger) {
        let triggers = this.task.triggers;
        let index = triggers.indexOf(trigger);
        let choices = { every: 'Every interval', cron: 'Cron', at: 'Once', idle: 'Inactivity', manual: 'Manual', message: 'User message', reply: 'Assistant reply', batch: 'Image batch', session: 'Session finished', task: 'Task finished', state: 'State changed', workspace: 'Workspace changed', external: 'External event' };
        this.select(row, 'Trigger', choices, trigger.event || trigger.kind, kind => {
            let defaults = { every: { everyMinutes: 30 }, cron: { cron: '0 9 * * *' }, at: {}, idle: { minutes: 20 }, manual: {} };
            triggers[index] = defaults[kind] ? { kind, ...defaults[kind] } : { kind: 'event', event: kind };
            if (index == 0) {
                this.facts = null;
            }
            this.draw();
        }).classList.add('llma-task-trigger');
        if (trigger.kind == 'event') {
            let options = ['message', 'reply'].includes(trigger.event) ? this.threads.slice(1) : ['task', 'state'].includes(trigger.event) ? this.references : null;
            if (this.task.threadId && ['message', 'reply'].includes(trigger.event)) {
                let linked = trigger.sourceId == this.task.threadId ? trigger.sourceId : '';
                this.select(row, 'Source', [[linked, translate('Selected chat')]], trigger.sourceId, () => {
                    delete trigger.sourceId;
                    this.draw();
                }).disabled = !trigger.sourceId || trigger.sourceId == this.task.threadId;
            }
            else if (options) {
                this.select(row, 'Source', [['', translate('Any')], ...options], trigger.sourceId, id => trigger.sourceId = id);
            }
            else if (!['batch', 'workspace'].includes(trigger.event) || trigger.sourceId) {
                this.input(row, 'Source ID (optional)', trigger, 'sourceId');
            }
        }
        else if (trigger.kind == 'every' || trigger.kind == 'idle') {
            this.input(row, 'Minutes', trigger, trigger.kind == 'every' ? 'everyMinutes' : 'minutes', 'number');
        }
        else if (trigger.kind == 'cron') {
            this.input(row, 'Cron expression', trigger, 'cron');
        }
        else if (trigger.kind == 'at') {
            this.input(row, 'Date and time', trigger, 'at', 'date');
        }
        this.button(row, 'Remove trigger', () => triggers.splice(index, 1), triggers.length == 1);
    }

    /** Editable ordered branches. The unconditional branch stays last. */
    drawBranches() {
        let host = this.branches;
        while (host.children.length > 2) {
            host.lastElementChild.remove();
        }
        let branches = this.task.branches;
        let fallback = branches.length && !branches.at(-1).when;
        for (let [index, branch] of branches.entries()) {
            let box = host.appendChild(createDiv(null, 'llma-task-branch'));
            let header = this.row(box);
            let title = branch.when ? (index ? 'Else if' : 'If') : (index ? 'Else' : 'Always');
            header.appendChild(createDiv(null, 'fw-semibold me-auto', escapeHtml(translate(title))));
            if (branch.when && index) {
                this.button(header, 'Move up', () => branches.splice(index - 1, 0, ...branches.splice(index, 1)));
            }
            this.button(header, 'Remove branch', () => branches.splice(index, 1));
            if (branch.when) {
                this.drawCondition(box, branch, 'when', 1);
            }
            for (let [step, action] of branch.actions.entries()) {
                this.drawAction(this.row(box), branch.actions, action, step);
            }
            this.button(this.row(box), '+ Action', () => {
                let terminal = ['run', 'pause', 'complete', 'defer', 'skip'].includes(branch.actions.at(-1)?.kind);
                branch.actions.splice(branch.actions.length - Number(terminal), 0, { kind: 'notify', text: '' });
            }, branch.actions.length >= 12);
        }
        let actions = this.row(host);
        this.button(actions, branches.length && branches[0].when ? '+ Else if' : '+ If', () =>
            branches.splice(branches.length - Number(fallback), 0, { when: this.newCondition(), actions: [{ kind: 'notify', text: '' }] }), branches.length >= 12);
        if (!fallback) {
            this.button(actions, branches.length ? '+ Else' : '+ Always', () => branches.push({ actions: [{ kind: 'skip' }] }), branches.length >= 12);
        }
    }

    /** Timers share a single runtime event kind. */
    firstEvent() {
        let trigger = this.task.triggers[0];
        return ['every', 'at', 'cron'].includes(trigger.kind) ? 'time' : trigger.event || trigger.kind;
    }

    /** A common first comparison that is easy to change. */
    newCondition() {
        return { field: 'event.kind', op: 'eq', value: this.firstEvent() };
    }

    /** Recursive condition builder. Wrapping a comparison in AND, OR or NOT keeps its existing values. */
    drawCondition(box, parent, key, depth) {
        let condition = parent[key];
        let group = box.appendChild(createDiv(null, 'llma-task-condition'));
        let row = this.row(group);
        let kind = ['all', 'any', 'not', 'ai'].find(k => k in condition) || 'field';
        let kinds = { field: 'Compare' };
        if (this.task.mode != 'silent') {
            kinds.ai = 'Ask AI';
        }
        if (depth < 6) {
            Object.assign(kinds, { all: 'All (AND)', any: 'Any (OR)', not: 'Not' });
        }
        this.select(row, 'Condition', kinds, kind, choice => {
            let children = condition.all || condition.any || [condition.not || condition];
            if (choice == 'field') {
                parent[key] = children[0]?.field ? children[0] : this.newCondition();
            }
            else if (choice == 'ai') {
                parent[key] = { ai: '' };
            }
            else {
                parent[key] = { [choice]: choice == 'not' ? children[0] : children };
            }
            this.draw();
        });
        if (kind == 'ai') {
            this.input(row, 'Yes or no question', condition, 'ai', 'prompt');
        }
        else if (kind == 'field') {
            let field = this.input(row, 'Field', condition, 'field');
            field.setAttribute('list', 'llma-task-fields');
            let ops = { eq: 'Equals', ne: 'Not equal', gt: '>', gte: '≥', lt: '<', lte: '≤', contains: 'Contains', matches: 'Matches glob', exists: 'Exists' };
            this.select(row, 'Operator', ops, condition.op, op => {
                condition.op = op;
                if (op == 'exists') {
                    delete condition.value;
                }
                else {
                    condition.value ??= '';
                }
                this.draw();
            });
            if (condition.op != 'exists') {
                this.input(row, 'Value', condition, 'value', 'scalar');
            }
        }
        else if (kind == 'not') {
            this.drawCondition(group, condition, 'not', depth + 1);
        }
        else {
            let children = condition[kind];
            for (let i = 0; i < children.length; i++) {
                this.drawCondition(group, children, i, depth + 1);
            }
            this.button(this.row(group), '+ Condition', () => children.push(this.newCondition()));
        }
        if (Array.isArray(parent) && parent.length > 1) {
            this.button(row, 'Remove condition', () => parent.splice(key, 1));
        }
    }

    /** One ordered action within a branch. */
    drawAction(row, actions, action, step) {
        let kind = action.kind;
        let choices = { notify: 'Notify', set: 'Set variable', increment: 'Increment', approval: 'Ask approval', trigger: 'Trigger task', defer: 'Defer', pause: 'Pause', complete: 'Complete', skip: 'Skip' };
        if (this.task.mode != 'silent') {
            Object.assign(choices, { run: 'Run assistant', tool: 'Call tool' });
        }
        this.select(row, step ? 'Then' : 'Action', choices, kind, choice => {
            actions[step] = { kind: choice };
            if (choice == 'increment') {
                actions[step].value = 1;
            }
            this.draw();
        }).classList.add('llma-task-action');
        if (kind == 'set' || kind == 'increment') {
            this.select(row, 'Scope', { task: 'Task', chat: 'Chat', assistant: 'Assistant' }, action.scope || 'task', scope => action.scope = scope);
            this.input(row, 'Key', action, 'key');
            this.input(row, 'Value', action, 'value', kind == 'set' ? 'scalar' : 'number');
        }
        else if (kind == 'defer') {
            this.input(row, 'Minutes', action, 'minutes', 'number');
        }
        else if (kind == 'trigger') {
            this.select(row, 'Target', [['', translate('Select task')], ...this.references], action.id, id => action.id = id);
        }
        else if (kind == 'tool') {
            let options = (this.tools || []).map(t => [t.id, t.name || t.id]);
            this.select(row, 'Tool', [['', translate('Select tool')], ...options], action.toolId, id => {
                action.toolId = id;
                this.drawBranches();
            });
            if (action.toolId && options.some(([id]) => id == action.toolId) && !this.selectedTools().includes(action.toolId)) {
                this.button(row, 'Allow tool for this task', () => {
                    let boxes = document.querySelectorAll('#llma-task-tools input');
                    [...boxes].find(box => box.value == action.toolId)?.click();
                });
            }
            this.input(row, 'Arguments (JSON)', action, 'args', 'json');
        }
        else if (kind == 'run') {
            this.input(row, 'Override prompt (optional)', action, 'prompt', 'prompt');
        }
        else if (kind == 'notify' || kind == 'approval') {
            this.input(row, 'Message', action, 'text', 'prompt');
        }
        if (step) {
            this.button(row, 'Move earlier', () => actions.splice(step - 1, 0, ...actions.splice(step, 1)));
        }
        this.button(row, 'Remove action', () => actions.splice(step, 1), actions.length == 1);
    }

    /** Catch mismatched sources and missing tool grants before either simulation or save. */
    validate() {
        if (!this.visible) {
            return;
        }
        let chat = this.task.threadId;
        if (chat && this.task.triggers.some(t => ['message', 'reply'].includes(t.event) && t.sourceId && t.sourceId != chat)) {
            throw new Error(translate('Message and reply triggers must use the selected chat. Change the trigger source or clear Chat.'));
        }
        let allowed = this.selectedTools();
        for (let branch of this.task.branches) {
            if (branch.actions.some(action => action.kind == 'tool' && !allowed.includes(action.toolId))) {
                throw new Error(translate('Choose an available tool for each tool action and allow it under Allowed tools.'));
            }
        }
    }

    /** Parse nested tool arguments on a copy so failures preserve exactly the user's input. */
    definition() {
        let definition = structuredClone(this.task);
        for (let branch of definition.branches) {
            for (let action of branch.actions) {
                if (action.kind == 'tool' && typeof action.args == 'string') {
                    action.args = JSON.parse(action.args || '{}');
                }
            }
        }
        // Inserting empty objects into an assistant-made task would turn a simple enable into a
        // user takeover of the definition. Preserve the original shape for unchanged controls.
        if (!definition.branches.length && !this.original?.branches) {
            delete definition.branches;
        }
        if (!Object.keys(definition.policy).length && !this.original?.policy) {
            delete definition.policy;
        }
        return definition;
    }

    /** Run the actual branch evaluator against sample facts without saving or running the task. */
    async preview() {
        let out = document.getElementById('llma-sched-preview-out');
        try {
            this.validate();
            let schedule = this.manager.definition();
            let facts = JSON.parse(this.facts.sample || '{}');
            let reply = await llmaRequest('LLMAssistantPreviewSchedule', { schedule, facts });
            let times = (reply.times || []).map(t => this.manager.when(t.utc || t));
            let actions = (reply.actions || []).map(a => a.kind || a);
            let match = reply.branch < 0 ? translate('No matching branch') : translate('Branch') + ' ' + (reply.branch + 1) + ' · ' + actions.join(' → ');
            out.textContent = [match, ...times].join(' · ');
        }
        catch (error) {
            out.textContent = llmaShortError(error) || translate('Could not test these conditions.');
        }
        out.scrollIntoView({ block: 'nearest' });
    }
}
