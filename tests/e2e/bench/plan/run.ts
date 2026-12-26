/**
 * The measurements of the plan screen (spec SYN §14, SYN-U-053…055): builds the page of main.tsx, opens it in Chromium
 * and prints a table. `pnpm --filter @watchpoint/e2e run bench:plan`. It runs by hand and on the schedule
 * (.github/workflows/ui-bench.yml), not for every pull request: machines without a GPU vary too much. The bounds are
 * wide, to see a relapse and not every variation.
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

const bounds = { openMs: 1_000, framesPerSecond: 20, busyPercent: 50, heapMegabytes: 200 };
const seconds = 10;

const out = mkdtempSync(join(tmpdir(), 'wp-plan-bench-'));
await build({
  configFile: false,
  root: import.meta.dirname,
  plugins: [react(), tailwindcss()],
  logLevel: 'warn',
  build: { outDir: out, emptyOutDir: true, chunkSizeWarningLimit: 4_000 },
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

// BENCH_CHROMIUM: another Chromium than the one Playwright installs.
const executablePath = process.env['BENCH_CHROMIUM'];
const browser = await chromium.launch({
  args: ['--enable-precise-memory-info'],
  ...(executablePath === undefined ? {} : { executablePath }),
});

/** Opens a plan of so many devices; `openMs` until it is drawn and listed. */
async function open(devices: number): Promise<{ page: Page; openMs: number }> {
  const page = await browser.newPage({ viewport: { width: 1600, height: 900 } });
  page.on('pageerror', (error) => {
    throw error;
  });
  await page.goto(`${origin}/index.html?devices=${String(devices)}`);
  await page.waitForFunction(
    (n) =>
      document.querySelectorAll('nav[aria-label="On this plan"] li').length === n && document.querySelector('canvas'),
    devices,
    { timeout: 120_000, polling: 'raf' },
  );
  await page.evaluate(() => new Promise((drawn) => requestAnimationFrame(() => requestAnimationFrame(drawn))));
  const openMs = Math.round(await page.evaluate(() => performance.now() - window.startedAt));
  await page.waitForTimeout(2_000);
  return { page, openMs };
}

/** Frames and main thread while 200 state changes arrive each second. */
async function underLoad(page: Page) {
  const measured = await page.evaluate(async (duration) => {
    const frames: number[] = [];
    let last = performance.now();
    let on = true;
    const tick = (time: number) => {
      frames.push(time - last);
      last = time;
      if (on) {
        requestAnimationFrame(tick);
      }
    };
    let long = 0;
    new PerformanceObserver((list) => {
      for (const entry of list.getEntries()) {
        long += entry.duration;
      }
    }).observe({ entryTypes: ['longtask'] });
    requestAnimationFrame(tick);
    window.load(200, duration);
    await new Promise((over) => setTimeout(over, duration * 1_000));
    on = false;
    frames.sort((a, b) => a - b);
    const alarms = document.querySelectorAll('nav li [aria-label="Alarm"]').length;
    return {
      framesPerSecond: Math.round(frames.length / duration),
      p95: Math.round(frames[Math.floor(frames.length * 0.95)] ?? 0),
      busyPercent: Math.round(long / (duration * 10)),
      alarms,
    };
  }, seconds);
  const heap = await page.evaluate(
    () => (performance as unknown as { memory: { usedJSHeapSize: number } }).memory.usedJSHeapSize,
  );
  return { ...measured, heapMegabytes: Math.round(heap / 1e6) };
}

/** Frames a second while the plan is dragged by hand, to and fro. */
async function panning(page: Page) {
  const box = (await page.locator('canvas').first().boundingBox()) ?? { x: 0, y: 0, width: 800, height: 600 };
  const x = box.x + box.width / 2;
  const y = box.y + box.height / 2;
  await page.evaluate(() => {
    const counter = window as unknown as { panFrames: number; panStarted: number; panOn: boolean };
    counter.panFrames = 0;
    counter.panStarted = performance.now();
    counter.panOn = true;
    const tick = () => {
      counter.panFrames += 1;
      if (counter.panOn) {
        requestAnimationFrame(tick);
      }
    };
    requestAnimationFrame(tick);
  });
  await page.mouse.move(x, y);
  await page.mouse.down();
  for (let i = 0; i < 120; i += 1) {
    await page.mouse.move(x + 200 * Math.sin(i / 10), y + 100 * Math.cos(i / 10));
    await page.waitForTimeout(16);
  }
  await page.mouse.up();
  return page.evaluate(() => {
    const counter = window as unknown as { panFrames: number; panStarted: number; panOn: boolean };
    counter.panOn = false;
    return Math.round(counter.panFrames / ((performance.now() - counter.panStarted) / 1_000));
  });
}

const failures: string[] = [];
const check = (what: string, ok: boolean) => {
  if (!ok) {
    failures.push(what);
  }
};

try {
  for (const devices of [1_000, 2_000]) {
    const { page, openMs } = await open(devices);
    const load = await underLoad(page);
    const panFramesPerSecond = await panning(page);
    console.log(JSON.stringify({ devices, openMs, ...load, panFramesPerSecond }));
    // A page that shows no state measured nothing.
    check(`${String(devices)} devices: no state arrived`, load.alarms > 0);
    if (devices === 1_000) {
      check(`SYN-U-053: 1,000 symbols opened in ${String(openMs)} ms`, openMs < bounds.openMs);
    }
    check(
      `SYN-U-054: ${String(load.framesPerSecond)} frames a second at ${String(devices)}`,
      load.framesPerSecond >= bounds.framesPerSecond,
    );
    check(
      `SYN-U-054: main thread ${String(load.busyPercent)} % busy at ${String(devices)}`,
      load.busyPercent < bounds.busyPercent,
    );
    await page.close();
  }
  const { page, openMs } = await open(5_000);
  const heap = await page.evaluate(
    () => (performance as unknown as { memory: { usedJSHeapSize: number } }).memory.usedJSHeapSize,
  );
  const heapMegabytes = Math.round(heap / 1e6);
  console.log(JSON.stringify({ devices: 5_000, openMs, heapMegabytes }));
  check(`SYN-U-055: ${String(heapMegabytes)} MB with 5,000 symbols`, heapMegabytes < bounds.heapMegabytes);
} finally {
  await browser.close();
  server.close();
  rmSync(out, { recursive: true, force: true });
}
if (failures.length > 0) {
  console.error(failures.join('\n'));
  process.exitCode = 1;
}
