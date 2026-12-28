/**
 * Dragging and selecting in the editor of a plan (spec SYN §9.1): builds the page of main.tsx, opens it in Chromium and
 * prints a table. `node bench/editor/run.ts`. By hand only: machines without a GPU vary too much for a bound.
 */
import tailwindcss from '@tailwindcss/vite';
import { chromium, type Page } from '@playwright/test';
import react from '@vitejs/plugin-react';
import { createReadStream, existsSync, mkdtempSync, rmSync, statSync } from 'node:fs';
import { createServer } from 'node:http';
import type { AddressInfo } from 'node:net';
import { tmpdir } from 'node:os';
import { extname, join } from 'node:path';
import { build } from 'vite';

const out = mkdtempSync(join(tmpdir(), 'wp-editor-bench-'));
await build({
  configFile: false,
  root: import.meta.dirname,
  plugins: [react(), tailwindcss()],
  logLevel: 'warn',
  build: { outDir: out, emptyOutDir: true, chunkSizeWarningLimit: 8_000 },
});
const types: Record<string, string> = { '.js': 'text/javascript', '.css': 'text/css', '.html': 'text/html' };
const server = createServer((request, response) => {
  const asked = join(out, new URL(request.url ?? '/', 'http://bench').pathname);
  const file = existsSync(asked) && statSync(asked).isFile() ? asked : join(out, 'index.html');
  response.writeHead(200, { 'Content-Type': types[extname(file)] ?? 'application/octet-stream' });
  createReadStream(file).pipe(response);
});
await new Promise<void>((ready) => server.listen(0, '127.0.0.1', ready));
const origin = `http://127.0.0.1:${String((server.address() as AddressInfo).port)}`;
const executablePath = process.env['BENCH_CHROMIUM'];
const browser = await chromium.launch(executablePath === undefined ? {} : { executablePath });

/** Runs a gesture; the frames it had, and the longest time the page did not answer. */
async function measured(page: Page, gesture: () => Promise<void>) {
  await page.evaluate(() => {
    const at = window as unknown as { frames: number[]; on: boolean };
    at.frames = [];
    at.on = true;
    let last = performance.now();
    const tick = () => {
      const now = performance.now();
      at.frames.push(now - last);
      last = now;
      if (at.on) {
        requestAnimationFrame(tick);
      }
    };
    requestAnimationFrame(tick);
  });
  await gesture();
  return page.evaluate(async () => {
    await new Promise((later) => requestAnimationFrame(() => setTimeout(later, 50)));
    const at = window as unknown as { frames: number[]; on: boolean };
    at.on = false;
    const frames = at.frames.slice(1).sort((a, b) => a - b);
    const part = (p: number) => Math.round(frames[Math.floor((frames.length - 1) * p)] ?? 0);
    return { medianMs: part(0.5), p95Ms: part(0.95), longestMs: part(1) };
  });
}

const rows: Record<string, object> = {};
for (const elements of [500, 2_000]) {
  const page = await browser.newPage({ viewport: { width: 1600, height: 900 } });
  page.on('pageerror', (error) => console.error(error));
  await page.goto(`${origin}/?elements=${String(elements)}`);
  page.on('console', (message) => {
    if (message.type() === 'error') {
      console.error(message.text());
    }
  });
  await page
    .waitForFunction(
      (n) => document.querySelector('[data-testid=plan-editor] select')?.childElementCount === n,
      elements,
      { timeout: 8_000 },
    )
    .catch(async (error: unknown) => {
      console.error(await page.locator('body').innerText());
      throw error;
    });
  await page.waitForTimeout(1_500);
  const canvas = page.getByTestId('editor-canvas');
  const box = (await canvas.boundingBox()) ?? { x: 0, y: 0, width: 0, height: 0 };
  const [x, y] = [box.x + box.width / 2, box.y + box.height / 2];
  const drag = async () => {
    await page.mouse.down();
    for (let i = 1; i <= 60; i += 1) {
      await page.mouse.move(x + 120 * Math.sin(i / 10), y + 60 * Math.sin(i / 7));
      await page.waitForTimeout(16);
    }
  };
  const row = (what: string) => `${String(elements)}: ${what}`;
  rows[row('select by click')] = await measured(page, async () => {
    for (let i = -5; i < 5; i += 1) {
      await page.mouse.click(x + i * 20, y);
    }
  });
  await canvas.focus();
  await page.keyboard.press('Escape');
  await page.mouse.move(x, y);
  // A symbol is under one of these points.
  for (let i = 0; i < 40; i += 1) {
    await page.mouse.click(x + i, y + i / 2);
    if ((await page.locator('[data-testid=plan-editor] option:checked').count()) === 1) {
      await page.mouse.move(x + i, y + i / 2);
      break;
    }
  }
  rows[row('drag one')] = await measured(page, drag);
  rows[row('let go of one')] = await measured(page, () => page.mouse.up());
  rows[row('select all')] = await measured(page, () => page.keyboard.press('Control+a'));
  // On one of them: found as before.
  for (let i = 0; i < 40; i += 1) {
    await page.mouse.move(x + i, y + i / 2);
    await page.mouse.down();
    await page.mouse.move(x + i + 10, y + i / 2);
    await page.mouse.up();
    if (
      (await page.getByRole('button', { name: 'Undo' }).isEnabled()) &&
      (await page.locator('[data-testid=plan-editor] option:checked').count()) > 1
    ) {
      break;
    }
    await page.keyboard.press('Control+a');
  }
  rows[row('drag all')] = await measured(page, drag);
  rows[row('let go of all')] = await measured(page, () => page.mouse.up());
  rows[row('undo')] = await measured(page, () => page.keyboard.press('Control+z'));
  rows[row('arrow key, all')] = await measured(page, () => page.keyboard.press('ArrowRight'));
  if (process.env['BENCH_PICTURE'] !== undefined) {
    await page.screenshot({ path: `${process.env['BENCH_PICTURE']}-${String(elements)}.png` });
  }
  await page.close();
}
console.table(rows);
await browser.close();
server.close();
rmSync(out, { recursive: true, force: true });
