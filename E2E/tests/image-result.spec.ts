import { test, expect, setScenarios, api, send, lastAssistant } from './fixtures';
import type { Page } from '@playwright/test';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

// What a generate_image result looks like in a chat. There is no image backend here, so the file the result names is written into the throwaway output folder, and the result the tool would have returned is put
// on a saved reply as the chat is read.

const FOLDER = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..', '.run', 'output', 'local', 'raw', 'e2e');
const FILE = 'a red fox (snow).png';
const ADDRESS = 'View/local/raw/e2e/a%20red%20fox%20%28snow%29.png';
const OTHER_FILE = 'another.png';
const OTHER_ADDRESS = `View/local/raw/e2e/${OTHER_FILE}`;
const PNG = Buffer.from('iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhWMyFwAAAABJRU5ErkJggg==', 'base64');
const WARNING = 'The writing model failed: it is away. The prompt was left as you wrote it.';

/** Sends a message, then opens the chat again with a generate_image call on its reply. `reply` is what the model writes; with `rounds` the saved reply also says the call came before that text. `later` is a second call's result, made after that text. */
async function chatWithImage(page: Page, result: Record<string, unknown>, { reply: text = `Here it is: [View image](${ADDRESS})`, rounds = false, later = null as Record<string, unknown> | null } = {}) {
    fs.mkdirSync(FOLDER, { recursive: true });
    fs.writeFileSync(path.join(FOLDER, FILE), PNG);
    fs.writeFileSync(path.join(FOLDER, OTHER_FILE), PNG);
    await setScenarios([{ match: 'draw a fox', rounds: [{ text: text }] }]);
    await send(page, 'draw a fox');
    await expect(lastAssistant(page)).toContainText('Here it is');
    // The reply is saved before the chat is read again.
    await expect(page.locator('#llma-stop-btn')).toBeHidden();
    await page.route('**/API/LLMAssistantGetThread', async route => {
        let response = await route.fetch();
        let body = await response.json();
        let reply = body.thread?.messages?.filter((m: any) => m.role == 'assistant').pop();
        if (reply) {
            reply.toolCalls = [{ id: 'img1', name: 'generate_image', arguments: { prompt: 'a red fox' }, result: { success: true, imageUrl: ADDRESS, prompt: 'a red fox', ...result } }];
            if (later) {
                reply.toolCalls.push({ id: 'img2', name: 'generate_image', arguments: { prompt: 'a second fox' }, result: { success: true, prompt: 'a second fox', ...later } });
            }
            reply.rounds = rounds ? [{ text: '', toolCallIds: ['img1'] }, { text: reply.content, toolCallIds: later ? ['img2'] : [] }] : undefined;
        }
        await route.fulfill({ response, json: body });
    });
    await page.evaluate(() => (0, eval)('llmaSwitchThread(LLMAState.activeThreadId)'));
}

test('an image address with encoded spaces is a link in a reply and loads in the card, which names no file size', async ({ llm }) => {
    await chatWithImage(llm, {});
    let link = lastAssistant(llm).locator('a', { hasText: 'View image' });
    await expect(link).toHaveAttribute('href', ADDRESS);
    let card = llm.locator('.llma-tool-extra .llma-asset-card');
    await expect(card).toHaveCount(1);
    await expect.poll(async () => await card.locator('img').evaluate((img: HTMLImageElement) => img.naturalWidth)).toBe(1);
    await expect(card.locator('.llma-asset-card-sub')).toHaveText('Image');
    await expect(llm.locator('.llma-tool-rewrite-notice')).toHaveCount(0);
});

test('Download on an image card saves the image, not its address', async ({ llm }) => {
    await chatWithImage(llm, {});
    let card = llm.locator('.llma-tool-extra .llma-asset-card');
    await card.locator('[data-asset-menu]').click();
    let saved = llm.waitForEvent('download');
    await llm.locator('.llma-asset-menu').getByText('Download').click();
    let download = await saved;
    expect(download.suggestedFilename()).toBe('a_red_fox.png');
    expect(fs.readFileSync(await download.path())).toEqual(PNG);
});

test('a saved file is named with the type of its address or data URI', async ({ llm }) => {
    let names = await llm.evaluate(() => ['data:video/mp4;base64,AAAA', 'data:video/quicktime;base64,AAAA', 'data:image/jpeg;base64,AAAA', 'View/local/raw/a.webm', 'View/local/raw/a.png', 'View/local/raw/a']
        .map(url => (window as any).llmaImageFileName('a_fox.png', url)));
    expect(names).toEqual(['a_fox.mp4', 'a_fox.mov', 'a_fox.jpg', 'a_fox.webm', 'a_fox.png', 'a_fox.png']);
});

test('a prompt rewrite that fell back is said under the image, once, with the reason', async ({ llm }) => {
    await chatWithImage(llm, { rewriteStatus: 'fallback', rewriteWarnings: [WARNING] });
    let notice = llm.locator('.llma-tool-rewrite-notice');
    await expect(notice).toBeVisible();
    await expect(notice).toContainText('The prompt was not enhanced.');
    await expect(notice).toContainText(WARNING);
    // The same result drawn again adds no second card or notice.
    await llm.evaluate(() => {
        let w = window as any;
        let bubble = document.querySelector('.llma-msg-row.assistant:last-of-type .llma-msg-bubble');
        w.llmaRenderToolResult(bubble, { id: 'img1', name: 'generate_image', result: { success: true, imageUrl: 'x', rewriteStatus: 'fallback' } });
    });
    await expect(notice).toHaveCount(1);
    await expect(llm.locator('.llma-tool-extra .llma-asset-card')).toHaveCount(1);
});

test('a rewrite that worked says nothing, and Use as Init gives core the address as it writes it', async ({ llm }) => {
    await chatWithImage(llm, { rewriteStatus: 'rewritten', rewriteWarnings: ['One part was tidied.'] });
    let card = llm.locator('.llma-tool-extra .llma-asset-card');
    await expect(card).toBeVisible();
    await expect(llm.locator('.llma-tool-rewrite-notice')).toHaveCount(0);
    await llm.evaluate(() => {
        (window as any).setCurrentImage = (src: string) => (window as any).sentAsInit = src;
    });
    await card.locator('[data-asset-menu]').click();
    await llm.locator('.llma-asset-menu').getByText('Use as Init').click();
    expect(await llm.evaluate(() => (window as any).sentAsInit)).toBe(`View/local/raw/e2e/${FILE}`);
});

// The model's text repeats the image (with a leading slash, another spelling of the same address) and shows one the reply has no card for.
const REPEATING = `Here it is:\n\n![the fox](/${ADDRESS})\n\nAnd an older one:\n\n![another](${OTHER_ADDRESS})`;

for (let rounds of [false, true]) {
    test(`an image the reply also writes into its text shows once, as the card (${rounds ? 'rounds saved' : 'no rounds saved'})`, async ({ llm }) => {
        await chatWithImage(llm, {}, { reply: REPEATING, rounds: rounds });
        await expect(llm.locator('.llma-tool-extra .llma-asset-card')).toHaveCount(1);
        await expect(llm.locator('.llma-tool-extra .llma-asset-card img')).toBeVisible();
        await expect(lastAssistant(llm).locator('img[alt="the fox"]')).toBeHidden();
        await expect(lastAssistant(llm).locator('img[alt="another"]')).toBeVisible();
        await expect(lastAssistant(llm)).toContainText('And an older one:');
        // Text drawn after the card, as a reply that is still arriving is, hides it too.
        await llm.evaluate(address => {
            let w = window as any;
            let bubble = [...document.querySelectorAll('.llma-msg-row.assistant .llma-msg-bubble')].pop() as HTMLElement;
            let segment = w.createDiv(null, 'llma-msg-text-segment');
            bubble.appendChild(segment);
            w.llmaSetRenderedHtml(segment, w.llmaRenderMarkdown(`Again: ![again](${address})`));
        }, ADDRESS);
        await expect(lastAssistant(llm)).toContainText('Again:');
        await expect(lastAssistant(llm).locator('img[alt="again"]')).toBeHidden();
    });
}

test('an image written into a reply that has no card for it stays', async ({ llm }) => {
    await setScenarios([{ match: 'show a picture', rounds: [{ text: `Here it is:\n\n![the fox](${ADDRESS})` }] }]);
    fs.mkdirSync(FOLDER, { recursive: true });
    fs.writeFileSync(path.join(FOLDER, FILE), PNG);
    await send(llm, 'show a picture');
    await expect(lastAssistant(llm).locator('img[alt="the fox"]')).toBeVisible();
});

test('a batch shows one image large, and a small one under it brings another up', async ({ llm }) => {
    // The text repeats the second image, which is not the one shown, then lists both and puts both in one paragraph.
    let reply = `Here it is:\n\n![the second](${OTHER_ADDRESS})\n\n1. ![listed one](${ADDRESS})\n2. ![listed two](${OTHER_ADDRESS})\n\n![pair one](${ADDRESS}) ![pair two](${OTHER_ADDRESS})`;
    await chatWithImage(llm, { imageUrls: [ADDRESS, OTHER_ADDRESS] }, { reply: reply });
    let gallery = llm.locator('.llma-image-gallery');
    let card = gallery.locator('.llma-asset-card');
    let thumbs = gallery.locator('.llma-gallery-thumb');
    await expect(gallery).toHaveCount(1);
    await expect(card).toHaveCount(1);
    await expect(thumbs).toHaveCount(2);
    await expect(card.locator('img')).toHaveAttribute('src', ADDRESS);
    await expect(thumbs.first()).toHaveAttribute('aria-pressed', 'true');
    await expect(card.locator('.llma-asset-card-title')).toBeHidden();
    await expect(lastAssistant(llm).locator('img[alt="the second"]')).toBeHidden();
    // No empty numbers or paragraphs stay where the images were.
    await expect(lastAssistant(llm).locator('ol')).toBeHidden();
    await expect(lastAssistant(llm).locator('p:has(img[alt="pair one"])')).toBeHidden();
    await thumbs.nth(1).click();
    await expect(card).toHaveCount(1);
    await expect(card.locator('img')).toHaveAttribute('src', OTHER_ADDRESS);
    await expect(thumbs.nth(1)).toHaveAttribute('aria-pressed', 'true');
    await expect(thumbs.first()).toHaveAttribute('aria-pressed', 'false');
    // The menu acts on the image shown.
    await card.locator('[data-asset-menu]').click();
    let saved = llm.waitForEvent('download');
    await llm.locator('.llma-asset-menu').getByText('Download').click();
    expect((await saved).suggestedFilename()).toBe('a_red_fox_2.png');
});

test('a single image has no row of small ones', async ({ llm }) => {
    await chatWithImage(llm, {});
    await expect(llm.locator('.llma-image-gallery .llma-asset-card')).toHaveCount(1);
    await expect(llm.locator('.llma-gallery-strip')).toBeHidden();
});

for (let rounds of [false, true]) {
    test(`two calls in one reply share a gallery that shows the newer image (${rounds ? 'rounds saved' : 'no rounds saved'})`, async ({ llm }) => {
        await chatWithImage(llm, {}, { rounds: rounds, later: { imageUrl: OTHER_ADDRESS } });
        let gallery = llm.locator('.llma-image-gallery');
        await expect(gallery).toHaveCount(1);
        await expect(gallery.locator('.llma-gallery-thumb')).toHaveCount(2);
        await expect(gallery.locator('.llma-asset-card img')).toHaveAttribute('src', OTHER_ADDRESS);
        await expect(gallery.locator('.llma-gallery-thumb').nth(1)).toHaveAttribute('aria-pressed', 'true');
        // It stands under the latest call that made an image.
        expect(await gallery.evaluate(el => el.previousElementSibling == [...el.parentElement!.querySelectorAll(':scope > .llma-tool-group')].pop())).toBe(true);
        // Drawing a result again neither adds its image twice nor moves the choice.
        await llm.evaluate(address => {
            let bubble = [...document.querySelectorAll('.llma-msg-row.assistant .llma-msg-bubble')].pop();
            (window as any).llmaRenderToolResult(bubble, { id: 'img1', name: 'generate_image', result: { success: true, imageUrl: address } });
        }, ADDRESS);
        await expect(gallery.locator('.llma-gallery-thumb')).toHaveCount(2);
        await expect(gallery.locator('.llma-asset-card img')).toHaveAttribute('src', OTHER_ADDRESS);
    });
}
