import { test, expect, api, clearRequests, mockRequests, setScenarios } from './fixtures';

test('guided profiles reach the model and keep fictional details in the character chat', async ({ llm }, info) => {
    await llm.locator('#llma-settings-btn').click();
    await llm.locator('.llma-modal-tab[data-tab="assistants"]').click();
    const profiles = [
        { role: 'personal', name: 'Daily Desk', instruction: 'practical personal assistant', remembers: true },
        { role: 'coding', name: 'Patch Partner', instruction: 'coding partner', remembers: false },
        { role: 'character', name: 'Mara', instruction: 'collaborative fictional scene', remembers: false }
    ];
    const ids: string[] = [];
    const threads: string[] = [];
    const note = await api(llm, 'LLMAssistantAddMemoryNote', { text: 'Prefers brass bookmarks', kind: 'preference', pinned: true });
    expect(note.success).toBe(true);
    try {
        for (const profile of profiles) {
            await llm.locator('#llma-profile-starter').selectOption(profile.role);
            await llm.locator('#llma-create-asst-btn').click();
            await llm.locator('#llma-asst-name').fill(profile.name);
            await expect(llm.locator('#llma-instr-area')).toHaveValue(new RegExp(profile.instruction));
            if (profile.role === 'character') {
                await expect(llm.locator('#llma-asst-roleplay')).toBeChecked();
                await llm.locator('#llma-character-identity').fill('Mara was a cartographer before she kept the lighthouse.');
                await llm.locator('#llma-character-voice').fill('Speaks in clipped sentences.');
                await llm.locator('#llma-character-appearance').fill('Brass lantern with a blue lens.');
                await llm.locator('#llma-character-references').fill('Keep the blue lens in every portrait.');
                await llm.locator('#llma-avatar-file').setInputFiles({
                    name: 'portrait.png', mimeType: 'image/png',
                    buffer: Buffer.from('iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+aC7sAAAAASUVORK5CYII=', 'base64')
                });
                await expect(llm.locator('#llma-avatar-preview img')).toHaveAttribute('src', /^data:/);
                await llm.locator('#llma-instr-preview').click();
                await expect(llm.locator('#llma-draft-prompt')).toContainText('Keep the blue lens in every portrait.');
            } else {
                await expect(llm.locator('#llma-character-identity')).toBeHidden();
            }
            await llm.locator('#llma-asst-editor').screenshot({ path: info.outputPath(profile.role + '-profile.png') });
            const saved = llm.waitForResponse('**/API/LLMAssistantSaveAssistant');
            await llm.locator('#llma-asst-save').click();
            const result = await (await saved).json();
            expect(result.success).toBe(true);
            ids.push(result.id);
            await expect(llm.locator('#llma-asst-editor')).toBeHidden();

            const profileRecord = (await api(llm, 'LLMAssistantGetAssistant', { assistantId: result.id })).assistant;
            expect(profileRecord.memoryExtraction).toBe(profile.remembers);
            expect(profileRecord.toolsEnabled).toBe(false);
            const message = 'Profile check for ' + profile.name;
            await clearRequests();
            await setScenarios([{ match: message, rounds: [{ text: 'Profile reply.' }] }]);
            const turn = await api(llm, 'LLMAssistantRunTurn', { assistantId: result.id, model: 'mock-model', message });
            expect(turn.success).toBe(true);
            threads.push(turn.threadId);
            const sent = (await mockRequests()).find(r => r.messages.some(m => m.role === 'user' && m.content.includes(message)));
            const system = sent.messages.find(m => m.role === 'system').content;
            expect(system).toContain(profile.instruction);
            if (profile.remembers) expect(system).toContain('Prefers brass bookmarks');
            else expect(system).not.toContain('Prefers brass bookmarks');
            if (profile.role === 'character') {
                expect(system).toContain('Brass lantern with a blue lens.');
                expect(system).toContain('Roleplay collaboratively.');
                const caption = await api(llm, 'LLMAssistantPreviewInstructions', { assistantId: result.id, model: 'mock-model', instructionId: 'caption' });
                expect(caption.prompt).not.toContain('Brass lantern with a blue lens.');
                await llm.locator(`.llma-list-edit[data-asst-id="${result.id}"]`).click();
                await expect(llm.locator('#llma-character-voice')).toHaveValue('Speaks in clipped sentences.');
                await llm.locator('#llma-asst-cancel').click();
                await llm.locator('#llma-settings-close').click();
                await llm.evaluate(async id => { await (window as any).llmaSwitchThread(id); }, turn.threadId);
                await llm.locator('#llma-asst-toggle').click();
                await clearRequests();
                await llm.getByRole('button', { name: 'Attach portrait' }).click();
                await expect(llm.locator('#llma-attachment-preview img')).toBeVisible();
                expect(await mockRequests()).toHaveLength(0);
                await llm.screenshot({ path: info.outputPath('portrait-attachment.png') });
            } else {
                expect(system).not.toContain('# Character sheet');
            }
        }
    } finally {
        for (const threadId of threads) await api(llm, 'LLMAssistantDeleteThread', { threadId });
        for (const assistantId of ids) await api(llm, 'LLMAssistantDeleteAssistant', { assistantId, scope: 'personal' });
        await api(llm, 'LLMAssistantDeleteMemoryNotes', { ids: [note.note.id] });
        await setScenarios([]);
    }
});
