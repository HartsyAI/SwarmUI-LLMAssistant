import { test, expect, api, enableCodeToolsGlobally, resetCodeTools, reopen, setMode, send, lastAssistant, setScenarios, turn, toolResults } from './fixtures';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { execFileSync } from 'node:child_process';

test('coding workflow connects a folder, recovers from mismatches, tests two files and reverts', async ({ llm }) => {
    test.setTimeout(240000);
    let permissions = await api(llm, 'LLMAssistantGetWorkspaces');
    test.skip(!permissions.canManageRoots || !permissions.canUseCode, 'Requires workspace admin and code permissions.');
    let folder = fs.mkdtempSync(path.join(os.tmpdir(), 'llma-coding-'));
    let git = (...args: string[]) => execFileSync('git', args, { cwd: folder, encoding: 'utf8' }).trim();
    let source = 'src/lib/limit.cjs';
    let original = '// return 5;\nmodule.exports = function limit() { return 5; };\n';
    let spec = 'limit.test.cjs';
    let id = '';
    let initial = (await api(llm, 'LLMAssistantGetTools')).tools;
    let extras = initial.filter((t: any) => ['code_map', 'code_check', 'code_git'].includes(t.id) && !t.enabled);
    try {
        fs.mkdirSync(path.join(folder, 'src/lib'), { recursive: true });
        fs.writeFileSync(path.join(folder, source), original);
        fs.writeFileSync(path.join(folder, '.llma.json'), JSON.stringify({checks:[{name:'unit',command:'node limit.test.cjs'}]}));
        git('init', '-q');
        git('add', '.');
        git('-c', 'user.email=test@localhost', '-c', 'user.name=Test', 'commit', '-qm', 'baseline');
        await enableCodeToolsGlobally(llm);
        for (let tool of extras) {
            expect((await api(llm, 'LLMAssistantSaveTool', { tool: {...tool, enabled:true}, scope:'shared' })).success).toBe(true);
        }
        await reopen(llm);
        await llm.locator('label[for="llma-mode-code"]').click();
        let picker = llm.locator('#llma-workspace-select');
        await picker.selectOption('__open__');
        let dialog = llm.getByRole('dialog', { name:'Open existing folder' });
        await dialog.locator('[name=path]').fill(folder);
        await dialog.locator('[name=label]').fill(path.basename(folder));
        await dialog.getByRole('checkbox').check();
        await dialog.getByRole('button', {name:'Share and open'}).click();
        await expect(picker).toHaveValue(/^root:/);
        id = (await picker.inputValue()).slice(5);
        await setMode(llm, 'ask');
        let bad = {name:'code_edit',arguments:{path:source,oldText:'return 4;',newText:'return 7;'}};
        await setScenarios([turn('locate limit', [
            {name:'code_map',arguments:{}},
            {name:'code_glob',arguments:{pattern:'src/limit.cjs'}},
            {name:'code_grep',arguments:{pattern:'return 5',path:'src'}},
            {name:'code_read',arguments:{path:source}}
        ],'Located.'), turn('raise limit', [bad,bad,
            {name:'code_edit',arguments:{path:source,line:2,oldText:'return 5;',newText:'return 7;'}},
            {name:'code_write',arguments:{path:spec,content:"require('node:assert/strict').equal(require('./src/lib/limit.cjs')(),7);\nconsole.log('limit passed');\n"}}
        ],'Updated.'), turn('verify limit', [
            {name:'code_check',arguments:{name:'unit'}},
            {name:'code_bash',arguments:{command:'node limit.test.cjs'}},
            {name:'code_git',arguments:{action:'status'}},
            {name:'code_todo',arguments:{todos:[{content:'Verify limit',status:'completed'}]}}
        ],'Verified.')]);
        llm.once('dialog', async confirmation => {
            expect(confirmation.message()).toContain('Confirm the current workspace');
            expect(confirmation.message()).toContain('root:' + id);
            await confirmation.accept();
        });
        await send(llm, 'locate limit');
        await expect(lastAssistant(llm)).toContainText('Located.');
        let discovery = await toolResults();
        expect(discovery[1]).toMatchObject({recursiveFallback:true,files:[source]});
        expect(discovery.every(r => r.success)).toBe(true);
        await send(llm, 'raise limit');
        let allow = llm.locator('.llma-tool-approval button[data-decision=allow]');
        await expect(llm.locator('.llma-edit-preview')).toContainText('return 4;');
        await allow.click();
        await expect(llm.locator('.llma-edit-preview')).toContainText(source + ':2');
        await allow.click();
        await allow.click();
        await expect(lastAssistant(llm)).toContainText('Updated.');
        let edits = await toolResults();
        expect(edits[1].error).toContain('already failed');
        expect(fs.readFileSync(path.join(folder, source),'utf8')).toBe(original.replace('{ return 5;', '{ return 7;'));
        await setMode(llm,'auto');
        await send(llm,'verify limit');
        await expect(lastAssistant(llm)).toContainText('Verified.',{timeout:45000});
        let results=await toolResults();
        expect(results).toHaveLength(4);
        expect(results.every(r => r.success),JSON.stringify(results)).toBe(true);
        expect(JSON.stringify(results[2])).toContain('limit.cjs');
        let tab = (name:string) => llm.locator('.llma-code-tabs [data-code-tab="'+name+'"]').click();
        await tab('terminal');
        await expect(llm.locator('.llma-terminal')).toContainText('limit passed');
        await tab('tasks');
        await expect(llm.locator('.llma-code-body')).toContainText('Verify limit');
        await tab('changes');
        await expect(llm.locator('.llma-change')).toHaveCount(2);
        llm.on('dialog', dialog => dialog.accept());
        await llm.locator('.llma-change-revert-all').click();
        await expect(llm.locator('.llma-change')).toHaveCount(0);
        let threadId = (await api(llm, 'LLMAssistantGetThreads')).threads[0].id;
        let saved = (await api(llm, 'LLMAssistantGetThread', { threadId })).thread;
        let checks = saved.messages.flatMap((m: any) => m.toolCalls || []).filter((c: any) => c.name == 'code_check');
        expect(checks).toHaveLength(1);
        expect(checks[0].checkStale).toBe(true);
        expect(git('status','--porcelain')).toBe('');
        expect(fs.readFileSync(path.join(folder,source),'utf8')).toBe(original);
        expect(fs.existsSync(path.join(folder,spec))).toBe(false);
    }
    finally {
        if (id) {
            await api(llm,'LLMAssistantDeleteWorkspaceRoot',{id});
        }
        for (let tool of extras) {
            await api(llm,'LLMAssistantSaveTool',{tool,scope:'shared'});
        }
        await resetCodeTools(llm);
        fs.rmSync(folder,{recursive:true,force:true});
    }
});
