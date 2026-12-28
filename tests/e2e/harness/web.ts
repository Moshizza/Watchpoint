import { chromium, expect, type Browser, type Page } from '@playwright/test';

/** A Chromium of the runner (CI: the preinstalled Chrome), or the one `UI_CONTRACT_CHROMIUM` names. */
export function launchChromium(): Promise<Browser> {
  const executablePath = process.env['UI_CONTRACT_CHROMIUM'];
  return chromium.launch(executablePath ? { executablePath } : process.env['CI'] ? { channel: 'chrome' } : {});
}

/** Signs in on the web client's sign-in page, which `page` shows. */
export async function signInOnWeb(page: Page, login: string, password: string): Promise<void> {
  await page.getByLabel('Login').fill(login);
  await page.getByLabel('Password', { exact: true }).fill(password);
  await page.getByRole('button', { name: 'Sign in' }).click();
  await expect(page.getByRole('button', { name: 'User menu' })).toBeVisible();
}
