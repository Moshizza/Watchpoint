/**
 * WEB-I-002 — The tabs of a browser renew their one sign-in at the same moment (#906, spec IDN §6.3, WEB §4): in Chromium, and every night
 * in Firefox and WebKit. The order that is rare by itself is forced here: nobody is signed out, and a tab that waits says so.
 */
import { expect, request, test, type Browser, type BrowserContext, type Page } from '@playwright/test';
import {
  launchWebBrowser,
  operatorLogin,
  operatorPassword,
  signInOnWeb,
  startNode,
  type RunningNode,
} from '../../harness/index.ts';

const refresh = '**/api/v1/auth/refresh';

let node: RunningNode;
let browser: Browser;
let context: BrowserContext;
let page: Page;

test.beforeEach(async () => {
  node = await startNode({ seed: 'm2-site.json' });
  browser = await launchWebBrowser();
  context = await browser.newContext({ locale: 'en-US', ignoreHTTPSErrors: true });
  page = await context.newPage();
  await page.goto(node.webUrl);
  await signInOnWeb(page, operatorLogin, operatorPassword);
});

test.afterEach(async () => {
  await browser?.close();
  const errors = (await node?.unexpectedErrors()) ?? [];
  await node?.dispose();
  expect(errors, 'node logged unexpected errors').toEqual([]);
});

const menu = (tab: Page) => tab.getByRole('button', { name: 'User menu' });
const connecting = (tab: Page) => tab.getByText('Connecting', { exact: true });

/** Loads the web client in a new tab; the first `times` renewals of the tab go through `first`. Gives the answers to its renewals. */
async function openTab(
  first: (goOn: () => Promise<void>, tab: Page) => Promise<void>,
  prepare?: (tab: Page) => Promise<void>,
  times = 1,
) {
  const tab = await context.newPage();
  await prepare?.(tab);
  const answers: number[] = [];
  tab.on('response', (response) => {
    if (response.url().endsWith('/api/v1/auth/refresh')) {
      answers.push(response.status());
    }
  });
  let left = times;
  await tab.route(refresh, async (route) => {
    if (left === 0) {
      await route.continue();
      return;
    }
    left -= 1;
    await first(() => route.continue(), tab);
  });
  await tab.goto(`${node.webUrl}/app/web/alarms`, { waitUntil: 'commit' });
  return { tab, answers };
}

test('WEB-I-002 another tab renews between the look at the cookie and the request, and a tab is closed while it renews', async () => {
  // A browser without the Web Locks API, or a tab that waited 5 s for another: two renew at once.
  const { tab, answers } = await openTab(
    async (goOn, waiting) => {
      await expect(connecting(waiting)).toBeVisible();
      await page.reload();
      await expect(menu(page)).toBeVisible();
      await goOn();
    },
    async (it) => {
      await it.addInitScript(() => Object.defineProperty(navigator, 'locks', { value: undefined }));
    },
    2, // One time is not enough: the start of the page asks a second time by itself.
  );
  await expect(menu(tab)).toBeVisible();
  await expect(tab.getByTestId('alarms-page')).toBeVisible();
  const late = answers.slice(0, 2).filter((status) => status >= 400);
  expect(late, 'both renewals must have come too late, or this shows nothing').toHaveLength(2);
  expect(answers.at(-1)).toBe(200);

  // A tab that renews holds the others back; closed in the middle of it, it holds nobody any more.
  let arrived = () => undefined as void;
  const held = new Promise<void>((resolve) => {
    arrived = resolve;
  });
  const { tab: closing } = await openTab(async () => arrived());
  await held;
  const { tab: next } = await openTab((goOn) => goOn());
  await expect(connecting(next)).toBeVisible();
  await closing.close();
  await expect(menu(next)).toBeVisible();

  // The others go on as well.
  await Promise.all([page.reload(), tab.reload()]);
  await expect(menu(page)).toBeVisible();
  await expect(menu(tab)).toBeVisible();
});

test('WEB-I-002 the answer to a renewal is lost: the tab says that it is connecting, and goes on', async () => {
  // The renewal reaches the node, and its answer never reaches the browser, which keeps the cookies of before.
  const cookies = await context.cookies();
  const outside = await request.newContext({ ignoreHTTPSErrors: true });
  const lost = await outside.post(`${node.webUrl}/api/v1/auth/refresh`, {
    headers: {
      Cookie: cookies.map((cookie) => `${cookie.name}=${cookie.value}`).join('; '),
      'X-Watchpoint-Csrf': cookies.find((cookie) => cookie.name === '__Host-wp_csrf')!.value,
    },
    data: {
      clientKind: 'web',
      clientInstanceId: await page.evaluate(() => localStorage.getItem('wp.clientInstanceId')),
      workstationId: null,
    },
  });
  expect(lost.status()).toBe(200);
  await outside.dispose();

  const { tab, answers } = await openTab((goOn) => goOn());
  await expect(connecting(tab)).toBeVisible();
  await expect(menu(tab)).toBeVisible({ timeout: 20_000 }); // The node takes the token of before again after 10 s (IDN §6.3).
  expect(answers[0]).toBe(409);
  expect(answers.at(-1)).toBe(200);
});
