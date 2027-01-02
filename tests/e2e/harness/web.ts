import { chromium, expect, firefox, test, webkit, type Browser, type Page } from '@playwright/test';
import { inTest, openPage } from './steps.ts';

/** A Chromium of the runner (CI: the preinstalled Chrome), or the one `UI_CONTRACT_CHROMIUM` names. */
export async function launchChromium(): Promise<Browser> {
  const executablePath = process.env['UI_CONTRACT_CHROMIUM'];
  return reporting(
    await chromium.launch(executablePath ? { executablePath } : process.env['CI'] ? { channel: 'chrome' } : {}),
  );
}

/** The browser of the web scenarios: Chromium, or the one `E2E_BROWSER` names (`firefox`, `webkit`: web-nightly.yml). */
export async function launchWebBrowser(): Promise<Browser> {
  const name = process.env['E2E_BROWSER'] ?? 'chromium';
  switch (name) {
    case 'chromium':
      return launchChromium();
    case 'firefox':
      return reporting(await firefox.launch());
    case 'webkit':
      return reporting(await webkit.launch());
    default:
      throw new Error(`E2E_BROWSER: unknown browser ${name}`);
  }
}

/**
 * Keeps what every open page shows, as text, when the browser is closed after a scenario that failed (failure-reporter.ts prints it).
 * Playwright does it by itself only for a context that is closed on its own, and only for its first page.
 */
function reporting(browser: Browser): Browser {
  const close = browser.close.bind(browser);
  browser.close = async (options) => {
    if (inTest() && test.info().status !== test.info().expectedStatus) {
      for (const page of browser.contexts().flatMap((context) => context.pages())) {
        const text = await page.ariaSnapshot({ timeout: 2_000 }).catch(() => '(page unreadable)');
        const { pathname } = new URL(page.url());
        await test.info().attach(openPage, { body: `# ${pathname}\n${text}`, contentType: 'application/yaml' });
      }
    }
    await close(options);
  };
  return browser;
}

/** Signs in on the web client's sign-in page, which `page` shows. */
export async function signInOnWeb(page: Page, login: string, password: string): Promise<void> {
  await page.getByLabel('Login').fill(login);
  await page.getByLabel('Password', { exact: true }).fill(password);
  await page.getByRole('button', { name: 'Sign in' }).click();
  await expect(page.getByRole('button', { name: 'User menu' })).toBeVisible();
}
