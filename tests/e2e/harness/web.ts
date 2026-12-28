import { chromium, expect, firefox, webkit, type Browser, type Page } from '@playwright/test';

/** A Chromium of the runner (CI: the preinstalled Chrome), or the one `UI_CONTRACT_CHROMIUM` names. */
export function launchChromium(): Promise<Browser> {
  const executablePath = process.env['UI_CONTRACT_CHROMIUM'];
  return chromium.launch(executablePath ? { executablePath } : process.env['CI'] ? { channel: 'chrome' } : {});
}

/** The browser of the web scenarios: Chromium, or the one `E2E_BROWSER` names (`firefox`, `webkit`: web-nightly.yml). */
export function launchWebBrowser(): Promise<Browser> {
  const name = process.env['E2E_BROWSER'] ?? 'chromium';
  switch (name) {
    case 'chromium':
      return launchChromium();
    case 'firefox':
      return firefox.launch();
    case 'webkit':
      return webkit.launch();
    default:
      throw new Error(`E2E_BROWSER: unknown browser ${name}`);
  }
}

/** Signs in on the web client's sign-in page, which `page` shows. */
export async function signInOnWeb(page: Page, login: string, password: string): Promise<void> {
  await page.getByLabel('Login').fill(login);
  await page.getByLabel('Password', { exact: true }).fill(password);
  await page.getByRole('button', { name: 'Sign in' }).click();
  await expect(page.getByRole('button', { name: 'User menu' })).toBeVisible();
}
