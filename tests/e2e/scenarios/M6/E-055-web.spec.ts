/**
 * E-055 — Web client operation only (Architecture/tests/e2e-scenarios.md §7): the finished bundle as the node serves it, in
 * Chromium, and every night in Firefox and WebKit. Steps 1 (also one window with panels), 2, 4 and 5; video (3) comes with T6.06.
 */
import { expect, test, type Browser, type BrowserContext, type Page } from '@playwright/test';
import {
  adminLogin,
  adminPassword,
  ApiDriver,
  grantOperator,
  launchWebBrowser,
  operatorLogin,
  operatorPassword,
  signInOnWeb,
  startNode,
  type RunningNode,
} from '../../harness/index.ts';

let node: RunningNode;
let browser: Browser;
let context: BrowserContext;
let problems: string[];

test.beforeEach(async () => {
  node = await startNode({ seed: 'm2-site.json' });
  browser = await launchWebBrowser();
  context = await browser.newContext({ locale: 'en-US', ignoreHTTPSErrors: true });
  problems = [];
  // What the page's policy (CSP) refuses is an error on the console, and nothing else says it.
  context.on('console', (message) => {
    if (message.type() === 'error' && message.text().includes('Content Security Policy')) {
      problems.push(message.text());
    }
  });
  context.on('weberror', (error) => problems.push(String(error.error())));
});

test.afterEach(async () => {
  await browser?.close();
  const errors = (await node?.unexpectedErrors()) ?? [];
  await node?.dispose();
  expect(errors, 'node logged unexpected errors').toEqual([]);
});

const live = (page: Page) => page.locator('[data-status="connected"]');

test('E-055 web client: sign-in, tabs of one browser, links, no configuration, networks', async () => {
  // Step 1: `/` leads to the web client; a link to a page of it asks for the sign-in and then opens that page.
  const page = await context.newPage();
  await page.goto(node.webUrl);
  await expect(page.getByRole('heading', { name: 'Sign in' })).toBeVisible();
  await signInOnWeb(page, operatorLogin, operatorPassword);
  await expect(live(page)).toBeVisible();

  // The page has no refresh token: neither can a script read the cookie nor is anything of the session stored.
  const cookies = await context.cookies();
  expect(cookies.find((c) => c.name === '__Host-wp_rt')).toMatchObject({
    httpOnly: true,
    secure: true,
    sameSite: 'Strict',
  });
  expect(await page.evaluate(() => document.cookie)).not.toContain('wp_rt');
  expect(await page.evaluate(() => Object.keys(localStorage).filter((key) => /token/i.test(key)))).toEqual([]);

  // Three more tabs at the same moment, and the first one loaded again: each goes on with the one session.
  const tabs = await Promise.all([1, 2, 3].map(() => context.newPage()));
  await Promise.all([page.reload(), ...tabs.map((tab) => tab.goto(`${node.webUrl}/app/web/alarms`))]);
  for (const tab of [page, ...tabs]) {
    await expect(tab.getByRole('button', { name: 'User menu' })).toBeVisible();
    await expect(live(tab)).toBeVisible();
  }
  await expect(tabs[0]!.getByTestId('alarms-page')).toBeVisible();

  // The node gives a session four live connections (API §8.7): a tab too many says that it has none, and gets one later.
  const extra = await context.newPage();
  await extra.goto(`${node.webUrl}/app/web/`);
  await expect(extra.locator('header [data-status="disconnected"]')).toBeVisible();
  await expect(extra.getByTestId('connection-banner')).toContainText('Close another one');
  await tabs.pop()!.close();
  await expect(live(extra)).toBeVisible({ timeout: 30_000 });
  tabs.push(extra);

  // The sign-out of one tab ends the session of all.
  await tabs[0]!.getByRole('button', { name: 'User menu' }).click();
  await tabs[0]!.getByRole('button', { name: 'Sign out' }).click();
  for (const tab of [page, ...tabs]) {
    await expect(tab.getByRole('heading', { name: 'Sign in' })).toBeVisible();
  }
  expect((await context.cookies()).map((c) => c.name)).not.toContain('__Host-wp_rt');
  await Promise.all(tabs.map((tab) => tab.close()));

  // Step 4: an administrator sees no configuration here, and the node refuses it to the web client's token.
  const answer = page.waitForResponse((r) => r.url().endsWith('/api/v1/auth/sign-in'));
  await signInOnWeb(page, adminLogin, adminPassword);
  const { accessToken, refreshToken } = (await (await answer).json()) as Record<string, unknown>;
  expect(refreshToken ?? null).toBeNull();
  await expect(page.getByText('Configuration', { exact: true })).toHaveCount(0);
  const refused = await page.request.post(`${node.webUrl}/api/v1/drafts`, {
    headers: { Authorization: `Bearer ${String(accessToken)}` },
    data: { name: 'x' },
  });
  expect(refused.status()).toBe(403);
  expect(((await refused.json()) as { code: string }).code).toBe('api.client_kind.not_allowed');

  // Step 5: this network is not allowed any more: the open page says so, and the session is kept.
  await node.stop();
  await node.configure({ Web: { AllowedNetworks: ['192.0.2.0/24'] } });
  await node.start();
  const sentence = page.getByRole('heading', { name: 'The web client cannot be used from this network.' });
  await expect(sentence).toBeVisible({ timeout: 60_000 });
  await page.getByRole('button', { name: 'Try again' }).click();
  await expect(page.getByRole('button', { name: 'Try again' })).toBeEnabled();
  await expect(sentence).toBeVisible();

  await node.stop();
  await node.configure({ Web: { AllowedNetworks: ['192.0.2.0/24', '127.0.0.0/8', '::1/128'] } });
  await node.start();
  await page.getByRole('button', { name: 'Try again' }).click();
  await expect(page.getByRole('button', { name: 'User menu' })).toBeVisible();
  await expect(live(page)).toBeVisible();

  expect(problems).toEqual([]);
});

interface Shown {
  title: string;
  onclick: (() => void) | null;
}
type Watched = typeof window & { shown: Shown[]; permission: NotificationPermission };

/** The WebKit of the runner never lets a page notify, whatever `grantPermissions` says (WEB §8): there the page is told that it may. */
const cannotNotify = process.env['E2E_BROWSER'] === 'webkit';

/** A headless browser keeps every tab visible and has no place for notifications: the page is told so, and the shown are kept. */
async function hide(page: Page, hidden: boolean): Promise<void> {
  await page.evaluate(
    (state) => {
      Object.defineProperty(document, 'visibilityState', { value: state, configurable: true });
      document.dispatchEvent(new Event('visibilitychange'));
    },
    hidden ? 'hidden' : 'visible',
  );
}

test('E-055 web client: an alarm while the tab is hidden', async () => {
  await context.grantPermissions(['notifications'], { origin: node.webUrl });
  await context.addInitScript((pretend) => {
    const shown: Shown[] = [];
    (window as Watched).shown = shown;
    const Real = window.Notification;
    (window as Watched).permission = Real.permission;
    window.Notification = class extends Real {
      static override get permission(): NotificationPermission {
        return pretend ? 'granted' : Real.permission;
      }
      static override requestPermission(): Promise<NotificationPermission> {
        return pretend ? Promise.resolve('granted') : Real.requestPermission();
      }
      constructor(title: string, options?: NotificationOptions) {
        super(title, options);
        shown.push(this as unknown as Shown);
      }
    };
  }, cannotNotify);
  const admin = await ApiDriver.signIn(adminLogin, adminPassword);
  await grantOperator(admin);
  await expect.poll(() => admin.connectionState('Simulator'), { timeout: 30_000 }).toBe('connected');
  const playSeed = await admin.quietSimulator('Simulator');

  // Step 1: the click for the notifications is also the one that lets the page play sounds.
  const page = await context.newPage();
  await page.goto(node.webUrl);
  await signInOnWeb(page, operatorLogin, operatorPassword);
  await expect(live(page)).toBeVisible();
  // As soon as this browser can, the pretence above goes.
  expect((await page.evaluate(() => (window as Watched).permission)) === 'granted').toBe(!cannotNotify);
  const notify = page.getByTestId('alarm-notify');
  await expect(notify).toHaveAttribute('aria-pressed', 'false');
  await notify.click();
  await expect(notify).toHaveAttribute('aria-pressed', 'true');
  await expect(page.getByTestId('alarm-sound-enable')).toHaveCount(0);

  // Step 2: a door is forced while nobody looks at the tab: one notification, and the title says it.
  await playSeed();
  await hide(page, true);
  const shown = () => page.evaluate(() => (window as Watched).shown.map((n) => n.title));
  await expect.poll(shown, { timeout: 45_000 }).toEqual([expect.stringContaining('Door forced')]);
  await expect.poll(() => page.title()).toContain('Door forced');

  await page.evaluate(() => (window as Watched).shown[0]!.onclick!());
  await hide(page, false);
  await expect.poll(() => page.title()).toBe('Watchpoint');
  const alarm = page.getByTestId('alarm-page');
  await expect(alarm.getByTestId('details-title')).toContainText('Door forced');
  await alarm.getByTestId('details-acknowledge').click();
  await expect(alarm.getByTestId('details-acknowledged')).toBeVisible();

  expect(problems).toEqual([]);
});

test('E-055 web client: one window with tabs, panels and a small screen', async () => {
  const page = await context.newPage();
  await page.goto(node.webUrl);
  await signInOnWeb(page, adminLogin, adminPassword);
  const tab = page.getByRole('tab');
  const panel = page.getByTestId('panel');
  const press = (name: string) => page.getByRole('button', { name, exact: true }).click();
  await expect(page).toHaveURL(/\/app\/web\/explore$/);

  // The address is that of the tab: the browser's back and forward move the tab, and a reload keeps everything.
  await page.getByText('Events', { exact: true }).first().click();
  await expect(page).toHaveURL(/\/app\/web\/events/);
  await page.goBack();
  await expect(page).toHaveURL(/\/explore$/);
  await expect(page.getByRole('button', { name: 'Forward' })).toBeEnabled();
  await page.goForward();
  await expect(page).toHaveURL(/\/events/);

  await press('Two panels');
  await expect(panel).toHaveCount(2);
  await panel.nth(1).click();
  await expect(page).toHaveURL(/\/explore$/);
  await page.reload();
  await expect(panel).toHaveCount(2);
  await expect(panel.nth(1)).toHaveAttribute('data-active', 'true');
  await expect(tab).toHaveCount(2);
  await page.goBack();
  await expect(panel).toHaveCount(2);
  await expect(page).toHaveURL(/\/app\/web\//);

  // A tablet: the side panels come when asked for. A phone: the same, with a word about it.
  const navigator = page.getByTestId('app-shell-navigator');
  await expect(navigator).toBeVisible();
  await page.setViewportSize({ width: 768, height: 1024 });
  await expect(navigator).toBeHidden();
  await expect(page.getByTestId('small-screen')).toBeHidden();
  await press('Open or close the navigator');
  await expect(navigator).toBeVisible();
  await press('Open or close the navigator');
  await expect(page.getByRole('button', { name: 'User menu' })).toBeInViewport({ ratio: 1 });
  await page.setViewportSize({ width: 390, height: 800 });
  await expect(page.getByTestId('small-screen')).toBeVisible();
  await expect(page.getByRole('button', { name: 'User menu' })).toBeInViewport({ ratio: 1 });

  expect(problems).toEqual([]);
});
