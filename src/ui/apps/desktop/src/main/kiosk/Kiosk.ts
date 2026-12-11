import { z } from 'zod';
import type { JsonFiles } from '../system/files.ts';

/** A route of the operation UI, the same rule as the bridge's (spec DSK §9.1). */
const routeSchema = z.string().regex(/^\/(?:[^/\s#\\][^\s#\\]{0,510})?$/);

/** `Ctrl+Alt+Shift+F12`: modifiers (Ctrl/Control, Alt/Option, Shift, Cmd/Meta/Super) then one key. */
const comboSchema = z.string().regex(/^(?:(?:Ctrl|Control|Alt|Option|Shift|Cmd|Command|Meta|Super)\+)*[^+\s]{1,12}$/i);

const kioskSchema = z.object({
  enabled: z.boolean(),
  profileId: z.string().min(1).max(100),
  route: routeSchema.optional(),
  /** Multi-screen walls: one more full-screen window per entry, on the monitor of that index. */
  windows: z
    .array(z.strictObject({ monitor: z.int().min(0).max(15), route: routeSchema }))
    .max(16)
    .optional(),
  /** The key combinations to press in order (each within 3 s of the previous one) to ask to leave. */
  exitSequence: z.array(comboSchema).min(1).max(8).optional(),
});
const kioskFileSchema = z.object({ kiosk: kioskSchema.optional() });

export interface KioskPolicy {
  profileId: string;
  route: string | undefined;
  windows: Array<{ monitor: number; route: string }>;
  exitSequence: KeyCombo[];
}

/** Used when the policy names no sequence: three presses of Ctrl+Alt+Shift+K. */
export const defaultExitSequence = ['Ctrl+Alt+Shift+K', 'Ctrl+Alt+Shift+K', 'Ctrl+Alt+Shift+K'];

/**
 * The kiosk section of the policy files (spec DSK §12). The machine-wide file is read first and its
 * section wins when it enables kiosk mode: a `--profile-file` chosen by whoever starts the shell can turn
 * kiosk mode on (it only restricts) but never off. An invalid section is ignored with a warning.
 */
export function readKioskPolicy(
  files: JsonFiles,
  options: { machineFile: string; policyFiles: readonly string[]; warn?: (message: string) => void },
): KioskPolicy | undefined {
  const ordered = [options.machineFile, ...options.policyFiles.filter((file) => file !== options.machineFile)];
  for (const file of ordered) {
    const content = files.read(file);
    if (content === undefined) {
      continue;
    }
    const parsed = kioskFileSchema.safeParse(content);
    if (!parsed.success) {
      options.warn?.(`kiosk: invalid kiosk section in a policy file (${file}); ignored`);
      continue;
    }
    const kiosk = parsed.data.kiosk;
    if (kiosk?.enabled === true) {
      return {
        profileId: kiosk.profileId,
        route: kiosk.route,
        windows: kiosk.windows ?? [],
        exitSequence: (kiosk.exitSequence ?? defaultExitSequence).map(parseCombo),
      };
    }
  }
  return undefined;
}

/** One key combination of an exit sequence. */
export interface KeyCombo {
  key: string;
  control: boolean;
  alt: boolean;
  shift: boolean;
  meta: boolean;
}

export function parseCombo(text: string): KeyCombo {
  const parts = text.split('+');
  const modifiers = new Set(parts.slice(0, -1).map((part) => part.toLowerCase()));
  return {
    key: (parts.at(-1) ?? '').toLowerCase(),
    control: modifiers.has('ctrl') || modifiers.has('control'),
    alt: modifiers.has('alt') || modifiers.has('option'),
    shift: modifiers.has('shift'),
    meta: modifiers.has('cmd') || modifiers.has('command') || modifiers.has('meta') || modifiers.has('super'),
  };
}

/** The fields of Electron's `before-input-event` input the guard reads. */
export interface KeyInput {
  type: string;
  key: string;
  control: boolean;
  alt: boolean;
  shift: boolean;
  meta: boolean;
}

/** What the administrator check through the node answered. */
export type ExitCheckResult = 'ok' | 'denied' | 'unreachable' | 'locked';

export interface KioskGuardOptions {
  policy: KioskPolicy;
  platform: 'win32' | 'linux' | 'darwin';
  /** Checks an administrator's credentials with the node; true only for a valid administrator. */
  verifyAdministrator(login: string, password: string): Promise<'ok' | 'denied' | 'unreachable'>;
  /** Shows the "leave kiosk mode" prompt (administrator sign-in). */
  showExitPrompt(): void;
  /** Quits the shell once leaving was allowed. */
  quit(): void;
  now?: () => number;
  log?: (message: string) => void;
}

/** Steps of the exit sequence must follow each other within this delay. */
const sequenceStepMs = 3_000;
/** Wrong administrator passwords in a row before the prompt locks for a while. */
const maxFailures = 5;
const lockMs = 60_000;

/**
 * Kiosk mode's rules in the main process (spec DSK §12, DSK-U-033): full-screen windows without menu or
 * frame; the shell's own quit and close shortcuts (Alt+F4, Ctrl/Cmd+Q, Ctrl/Cmd+W, F11, Cmd+H/M) are
 * swallowed and any close or quit is refused; the configured key sequence only opens the exit prompt,
 * and the shell quits only after the node confirmed an administrator's password. Electron-free.
 */
export class KioskGuard {
  private readonly options: KioskGuardOptions;
  private readonly now: () => number;
  private progress = 0;
  private lastStepAt = 0;
  private exitAllowed = false;
  private failures = 0;
  private lockedUntil = 0;

  constructor(options: KioskGuardOptions) {
    this.options = options;
    this.now = options.now ?? Date.now;
  }

  get policy(): KioskPolicy {
    return this.options.policy;
  }

  /** Options for every kiosk window (`BrowserWindow` constructor). */
  windowOptions(): {
    kiosk: true;
    fullscreen: true;
    frame: false;
    autoHideMenuBar: true;
    minimizable: false;
    closable: false;
  } {
    return { kiosk: true, fullscreen: true, frame: false, autoHideMenuBar: true, minimizable: false, closable: false };
  }

  /**
   * `before-input-event`: returns true when the input must be swallowed (`event.preventDefault()`).
   * Every key-down advances or resets the exit sequence; matching keys are swallowed too.
   */
  onInput(input: KeyInput): boolean {
    if (input.type !== 'keyDown') {
      return false;
    }
    const sequenceKey = this.advanceSequence(input);
    return sequenceKey || this.isBlocked(input);
  }

  /** A window asks to close: refused unless leaving was allowed. */
  canClose(): boolean {
    return this.exitAllowed;
  }

  /** The app asks to quit (menu role, OS logout excepted by Electron): refused unless leaving was allowed. */
  canQuit(): boolean {
    return this.exitAllowed;
  }

  /** The exit prompt submitted an administrator's credentials. */
  async attemptExit(login: string, password: string): Promise<ExitCheckResult> {
    if (this.now() < this.lockedUntil) {
      return 'locked';
    }
    const result = await this.options.verifyAdministrator(login, password);
    if (result === 'ok') {
      this.failures = 0;
      this.exitAllowed = true;
      this.options.log?.('kiosk: exit allowed by an administrator');
      this.options.quit();
      return 'ok';
    }
    if (result === 'denied') {
      this.failures++;
      this.options.log?.('kiosk: exit refused (invalid administrator credentials)');
      if (this.failures >= maxFailures) {
        this.failures = 0;
        this.lockedUntil = this.now() + lockMs;
        return 'locked';
      }
    } else {
      this.options.log?.('kiosk: exit check failed (node unreachable)');
    }
    return result;
  }

  private advanceSequence(input: KeyInput): boolean {
    const sequence = this.options.policy.exitSequence;
    if (isModifierOnly(input.key)) {
      return false; // Pressing Ctrl, Alt… on the way to a combination neither advances nor resets.
    }
    const now = this.now();
    if (this.progress > 0 && now - this.lastStepAt > sequenceStepMs) {
      this.progress = 0;
    }
    const expected = sequence[this.progress];
    const first = sequence[0];
    if (expected !== undefined && matches(expected, input)) {
      this.progress++;
    } else if (first !== undefined && matches(first, input)) {
      this.progress = 1;
    } else {
      this.progress = 0;
      return false;
    }
    this.lastStepAt = now;
    if (this.progress === sequence.length) {
      this.progress = 0;
      this.options.log?.('kiosk: exit sequence entered');
      this.options.showExitPrompt();
    }
    return true;
  }

  private isBlocked(input: KeyInput): boolean {
    const key = input.key.toLowerCase();
    const command = this.options.platform === 'darwin' ? input.meta : input.control;
    return (
      (input.alt && key === 'f4') ||
      key === 'f11' ||
      (command && (key === 'q' || key === 'w' || key === 'n' || key === 't')) ||
      (this.options.platform === 'darwin' && input.meta && (key === 'h' || key === 'm'))
    );
  }
}

function matches(combo: KeyCombo, input: KeyInput): boolean {
  return (
    combo.key === input.key.toLowerCase() &&
    combo.control === input.control &&
    combo.alt === input.alt &&
    combo.shift === input.shift &&
    combo.meta === input.meta
  );
}

const isModifierOnly = (key: string) => ['control', 'alt', 'shift', 'meta', 'altgraph'].includes(key.toLowerCase());

/**
 * The node endpoint that checks an administrator's credentials for leaving kiosk mode (spec DSK §12,
 * API in DSK §12.1): `204` valid administrator, `401`/`403` refused, anything else unreachable.
 */
export const kioskExitCheckPath = '/api/v1/workstations/kiosk-exit-check';

export type FetchLike = (
  url: string,
  init: { method: 'POST'; headers: Record<string, string>; body: string; signal: AbortSignal },
) => Promise<{ status: number }>;

/** Asks the node shown in the kiosk window (pinning applies: the UI session's fetch). */
export async function checkAdministrator(
  fetch: FetchLike,
  origin: string | undefined,
  login: string,
  password: string,
): Promise<'ok' | 'denied' | 'unreachable'> {
  if (origin === undefined) {
    return 'unreachable';
  }
  try {
    const response = await fetch(new URL(kioskExitCheckPath, origin).toString(), {
      method: 'POST',
      headers: { 'content-type': 'application/json' },
      body: JSON.stringify({ login, password }),
      signal: AbortSignal.timeout(10_000),
    });
    if (response.status === 204) {
      return 'ok';
    }
    return response.status === 401 || response.status === 403 ? 'denied' : 'unreachable';
  } catch {
    return 'unreachable';
  }
}
