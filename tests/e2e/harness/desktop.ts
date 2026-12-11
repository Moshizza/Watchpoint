import { mkdtemp, rm } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { _electron as electron, expect, type ElectronApplication, type Page } from '@playwright/test';
import { desktopShell } from './paths.ts';

export interface Desktop {
  readonly app: ElectronApplication;
  /** The shell window (profiles page, then the node UI). */
  readonly page: Page;
  /** The shell's user data folder: profile store, token vault, logs (DSK §7). */
  readonly userData: string;
  /** Adds a site profile from the profiles page; the window then loads the node UI (DSK §4). */
  addSite(url: string): Promise<void>;
  signIn(login: string, password: string): Promise<void>;
  /**
   * Opens a route of the operation UI in the main window, the way the shell does for a clicked notification
   * (`wp:event.navigate`, DSK §9): the desktop UI runs on a memory router, so the URL cannot be changed.
   * Used for the journals, which the shell offers no navigation to yet (#278).
   */
  navigate(route: string): Promise<void>;
  close(): Promise<void>;
}

/**
 * Launches the built desktop shell (global set-up: `pnpm --filter @watchpoint/desktop build`) with an empty
 * profile store: a fresh `--user-data-dir` per launch, `--new-instance` so runs never meet a running shell.
 * Unpackaged = development build, so `http://localhost` sites are allowed (DSK §8).
 */
export async function launchDesktop(options: { language?: string } = {}): Promise<Desktop> {
  const userData = await mkdtemp(join(tmpdir(), 'wp-desktop-'));
  const language = options.language ?? 'en_US.UTF-8';
  const env = { ...process.env, LANG: language, LC_ALL: language } as Record<string, string>;
  delete env['WATCHPOINT_DEV_URL'];
  const app = await electron.launch({
    args: [
      desktopShell,
      `--user-data-dir=${userData}`,
      '--new-instance',
      ...(process.getuid?.() === 0 ? ['--no-sandbox'] : []),
    ],
    env,
  });
  const page = await app.firstWindow();

  return {
    app,
    page,
    userData,
    async addSite(url: string) {
      await expect(page.getByText('No site yet.')).toBeVisible();
      await page.getByLabel('Node address').fill(url);
      await page.getByRole('button', { name: 'Add' }).click();
      await expect(page).toHaveURL(new RegExp(`^${escape(url)}/app/desktop/`), { timeout: 30_000 });
    },
    async signIn(login: string, password: string) {
      const heading = page.getByRole('heading', { name: 'Sign in' });
      await expect(heading).toBeVisible({ timeout: 30_000 });
      // A sign-in can fail with an internal error while the user directory is read synchronously (#272): try again,
      // a few times, when the page shows an error instead of leaving the sign-in form.
      for (let attempt = 1; ; attempt++) {
        await page.getByLabel('Login').fill(login);
        await page.getByLabel('Password', { exact: true }).fill(password);
        await page.getByRole('button', { name: 'Sign in' }).click();
        const error = page.getByRole('alert').filter({ hasText: /\S/ });
        const outcome = await Promise.race([
          heading.waitFor({ state: 'hidden', timeout: 15_000 }).then(() => 'signed' as const),
          error
            .first()
            .waitFor({ state: 'visible', timeout: 15_000 })
            .then(() => 'error' as const),
        ]).catch(() => 'timeout' as const);
        // Only an error on the sign-in form itself (still shown) is retried; an alert of the signed-in shell is not.
        if (outcome !== 'error' || attempt >= 5 || !(await heading.isVisible())) {
          return;
        }
        await page.waitForTimeout(500);
      }
    },
    async navigate(route: string) {
      await app.evaluate(({ BrowserWindow }, path) => {
        const [main] = BrowserWindow.getAllWindows();
        main?.webContents.send('wp:event.navigate', path);
      }, route);
    },
    async close() {
      await app.close().catch(() => undefined);
      await rm(userData, { recursive: true, force: true });
    },
  };
}

function escape(text: string): string {
  return text.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
}
