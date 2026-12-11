import { test, type ElectronApplication, type Page } from '@playwright/test';
import type { ApiDriver } from './api.ts';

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
 * Known product issue: `PUT /users/{id}/grants` reads the user directory synchronously (escalation guard), which
 * fails whenever the database pool must open a new connection ("asynchronously only"). `grantOperator` retries;
 * scenarios allow the resulting log line.
 */
export const grantsIssueAllowedErrors: readonly RegExp[] = [
  /Unhandled exception for PUT \/api\/v1\/users\/\{id:guid\}\/grants/,
];

/**
 * Gives the seed operator its grants (the dev seed creates users without rights, HST §9). The seed's own
 * administrator calls it once the node is up. Retried: see `grantsIssueAllowedErrors`.
 */
export async function grantOperator(admin: ApiDriver): Promise<void> {
  for (let attempt = 1; ; attempt++) {
    try {
      await admin.grant(operatorLogin, operatorPermissions);
      return;
    } catch (error) {
      if (attempt >= 5) {
        throw error;
      }
      await new Promise((resolve) => setTimeout(resolve, 200));
    }
  }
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
  grants: 'ISSUE-GRANTS',
  alarmTimelineActor: 'ISSUE-ACTOR',
  deviceAlarmHistory: 'ISSUE-DEVICE-HISTORY',
} as const;
