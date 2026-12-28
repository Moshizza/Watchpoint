import { mkdtemp, rm, writeFile } from 'node:fs/promises';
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
  /** The first step of a sign-in that asks for more after the password (IDN §10). */
  enterPassword(login: string, password: string): Promise<void>;
  close(): Promise<void>;
}

/**
 * Launches the built desktop shell (global set-up: `pnpm --filter @watchpoint/desktop build`) with an empty
 * profile store: a fresh `--user-data-dir` per launch, `--new-instance` so runs never meet a running shell.
 * Unpackaged = development build, so `http://localhost` sites are allowed (DSK §8).
 */
export async function launchDesktop(
  options: {
    language?: string;
    /** More switches of Chromium, for a scenario that needs a certificate of its own to be trusted. */
    args?: readonly string[];
    /** Sites of the profile store from the start (`--profile-file`, DSK §4.1). */
    profiles?: readonly Record<string, unknown>[];
  } = {},
): Promise<Desktop> {
  const userData = await mkdtemp(join(tmpdir(), 'wp-desktop-'));
  const profileFile = join(userData, 'profiles-policy.json');
  if (options.profiles) {
    await writeFile(profileFile, JSON.stringify({ profiles: options.profiles }));
  }
  const language = options.language ?? 'en_US.UTF-8';
  const env = { ...process.env, LANG: language, LC_ALL: language } as Record<string, string>;
  delete env['WATCHPOINT_DEV_URL'];
  const app = await electron.launch({
    args: [
      desktopShell,
      `--user-data-dir=${userData}`,
      '--new-instance',
      ...(options.profiles ? [`--profile-file=${profileFile}`] : []),
      ...(options.args ?? []),
      ...(process.getuid?.() === 0 ? ['--no-sandbox'] : []),
    ],
    env,
  });
  const page = await app.firstWindow();
  const enterPassword = async (login: string, password: string) => {
    await page.getByLabel('Login').fill(login);
    await page.getByLabel('Password', { exact: true }).fill(password);
    await page.getByRole('button', { name: 'Sign in' }).click();
  };

  return {
    app,
    page,
    userData,
    enterPassword,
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
        await enterPassword(login, password);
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
    async close() {
      // A page with unsaved changes does not let itself be closed, as after a scenario that failed in an editor.
      const { pid } = app.process();
      const closed = app.close().catch(() => undefined);
      const timer = setTimeout(() => {
        if (pid !== undefined) {
          process.kill(pid, 'SIGKILL');
        }
      }, 10_000);
      await closed;
      clearTimeout(timer);
      await rm(userData, { recursive: true, force: true });
    },
  };
}

function escape(text: string): string {
  return text.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
}
