import { readFile } from 'node:fs/promises';
import { join } from 'node:path';
import { expect, test, type ElectronApplication, type Locator, type Page } from '@playwright/test';
import type { ApiDriver } from './api.ts';
import type { RunningNode } from './node.ts';
import type { Desktop } from './desktop.ts';
import { repoRoot } from './paths.ts';

/** The seed operator of `m2-site.json` (e2e-scenarios §3). Development seed value, not a secret. */
export const operatorLogin = 'operator';
export const operatorPassword = 'E2e-Console-2!';

/**
 * Operation grants of the M2 operator on the whole site (RGT §4.1): devices, events and history, alarms, every
 * command. No `operate.personalData.view`: holder names stay masked for the operator (E-016).
 */
export const operatorPermissions: readonly string[] = [
  'operate.devices.view',
  'operate.events.view',
  'operate.events.export',
  'operate.history.view',
  'operate.notes.create',
  'alarms.view',
  'alarms.acknowledge',
  'alarms.comment',
  'alarms.transfer',
  'alarms.shelve',
  'alarms.close',
  'alarms.mute',
  'commands.*',
];

/**
 * After a failed scenario, prints what the main window shows and the node's error lines with their context, so a CI
 * log explains the failure without the report artifact.
 */
export async function reportFailure(desktop: Desktop | undefined, node: RunningNode | undefined): Promise<void> {
  const info = test.info();
  if (info.status === info.expectedStatus) {
    return;
  }
  const page = desktop
    ? await desktop.page
        .locator('body')
        .innerText({ timeout: 2_000 })
        .catch(() => '(page unreadable)')
    : '';
  const lines = node ? (await readFile(node.logFile, 'utf8').catch(() => '')).split('\n') : [];
  const errors = lines.flatMap((line, index) =>
    /^\[\d{2}:\d{2}:\d{2} (ERR|FTL|WRN)\]/.test(line) ? lines.slice(index, index + 6) : [],
  );
  console.log(`--- ${info.title}: main window text ---\n${page.slice(0, 3_000)}`);
  console.log(`--- ${info.title}: node warnings and errors (last 80 lines) ---\n${errors.slice(-80).join('\n')}`);
}

/**
 * Gives the seed operator its grants (the dev seed creates users without rights, HST §9). The seed's own
 * administrator calls it once the node is up.
 */
export async function grantOperator(admin: ApiDriver): Promise<void> {
  await admin.grant(operatorLogin, operatorPermissions);
}

/** A tone the operation UI played (sounds/webAudio.ts: one oscillator per beep). */
export interface Tone {
  frequency: number;
  at: number;
}

/**
 * Records the alarm tones of every page of the shell (UIO §9): wraps `AudioContext` so each oscillator start is
 * logged with its frequency and wall time, then forwards to the real one. High = 880 Hz beeps, critical = 988/740 Hz
 * alternation, medium = 660 Hz, low = 523 Hz (`bandPatterns`).
 */
export async function recordTones(app: ElectronApplication): Promise<void> {
  await app.context().addInitScript(() => {
    const tones: { frequency: number; at: number }[] = [];
    (window as unknown as { __wpTones: typeof tones }).__wpTones = tones;
    const Real = window.AudioContext;
    if (Real === undefined) {
      return;
    }
    class Recording extends Real {
      override createOscillator(): OscillatorNode {
        const oscillator = super.createOscillator();
        const start = oscillator.start.bind(oscillator);
        oscillator.start = (when?: number) => {
          tones.push({ frequency: oscillator.frequency.value, at: Date.now() });
          start(when);
        };
        return oscillator;
      }
    }
    window.AudioContext = Recording;
  });
}

/** Tones recorded on `page` since `since` (epoch ms). */
export async function tonesSince(page: Page, since = 0): Promise<Tone[]> {
  const tones = await page.evaluate(() => (window as unknown as { __wpTones?: Tone[] }).__wpTones ?? []);
  return tones.filter((tone) => tone.at >= since);
}

/** The band frequencies of `bandPatterns` (sounds/webAudio.ts). */
export const toneFrequencies = { critical: [988, 740], high: [880], medium: [660], low: [523] } as const;

/** Waits until `at` (epoch ms) has passed, then gives the check `within` ms (at least 1 s). */
export function deadline(at: number, within: number): number {
  return Math.max(1_000, at + within - Date.now());
}

/**
 * A check blocked by a filed product issue (e2e-scenarios §1): annotates the test with the issue so it shows in every
 * report, and returns whether to run the check (`E2E_STRICT=1`).
 */
export function knownIssue(url: string): boolean {
  test.info().annotations.push({ type: 'issue', description: url });
  return process.env['E2E_STRICT'] === '1';
}

/** Product issues that block M2 checks (run with `E2E_STRICT=1`, see `knownIssue`). */
export const issues = {
  names: 'https://github.com/Moshizza/Watchpoint/issues/274',
  deviceAlarmHistory: 'https://github.com/Moshizza/Watchpoint/issues/275',
  historyEndpoints: 'https://github.com/Moshizza/Watchpoint/issues/276',
} as const;

/**
 * Records every state the inline status of one command button shows (`command-status` `data-state`, UIO §10.1)
 * from now on; the returned function reads them, without repeats.
 */
export async function recordCommandStates(page: Page, testId: string): Promise<() => Promise<string[]>> {
  await page.evaluate((id) => {
    const seen: string[] = [];
    (window as unknown as { __wpCommandStates: string[] }).__wpCommandStates = seen;
    const read = () => {
      const status = document.querySelector(`[data-testid="${id}"] [data-testid="command-status"]`);
      const state = status?.getAttribute('data-state');
      if (state && seen.at(-1) !== state) {
        seen.push(state);
      }
    };
    new MutationObserver(read).observe(document.body, {
      subtree: true,
      childList: true,
      attributes: true,
      attributeFilter: ['data-state'],
    });
  }, testId);
  return () => page.evaluate(() => (window as unknown as { __wpCommandStates: string[] }).__wpCommandStates);
}

/**
 * Sends a device page command (CommandButton): its parameters with their defaults, then the risk confirmation.
 * Resolves with the time the command left the page.
 */
export async function sendCommandFromPage(
  page: Page,
  command: Locator,
  options: { confirm: boolean; parameters?: (form: Locator) => Promise<void> },
): Promise<number> {
  await command.getByTestId('command-button').click();
  const form = command.getByTestId('command-parameters');
  if (await form.isVisible()) {
    await options.parameters?.(form);
    await form.getByTestId('command-parameters-send').click();
  }
  if (options.confirm) {
    const dialog = page.getByTestId('confirm-dialog');
    await expect(dialog).toBeVisible();
    await dialog.getByTestId('dialog-confirm').click();
  }
  return Date.now();
}

/** Switches the operation UI language from the user menu (UIO §3, E-001) and closes the menu again. */
export async function setLanguage(page: Page, culture: 'en' | 'fr' | 'ar'): Promise<void> {
  const menuButton = page.locator('button[aria-haspopup="menu"]').first();
  await menuButton.click();
  await page.getByRole('menu').locator('select').first().selectOption(culture);
  await expect(page.locator('html')).toHaveAttribute('lang', new RegExp(`^${culture}`));
  await menuButton.click();
  await expect(page.getByRole('menu')).toHaveCount(0);
}

/** A translation of the simulator package (`i18n/<culture>.json`, C-SIM §9), e.g. `errors.refused`. */
export async function simulatorText(culture: 'en' | 'fr' | 'ar', key: string): Promise<string> {
  const file = join(repoRoot, 'src/integrations/Watchpoint.Integration.Simulator/i18n', `${culture}.json`);
  let node: unknown = (JSON.parse(await readFile(file, 'utf8')) as { packages: unknown }).packages;
  for (const part of ['watchpoint', 'integration', 'simulator', ...key.split('.')]) {
    node = (node as Record<string, unknown>)[part];
  }
  if (typeof node !== 'string') {
    throw new Error(`no simulator text ${key} in ${culture}`);
  }
  return node;
}
