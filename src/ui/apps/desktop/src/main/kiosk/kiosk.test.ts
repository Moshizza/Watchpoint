import { describe, expect, it } from 'vitest';
import { memoryJsonFiles } from '../system/files.ts';
import { CrashRecovery } from '../windows/CrashRecovery.ts';
import {
  checkAdministrator,
  KioskGuard,
  parseCombo,
  readKioskPolicy,
  type KeyInput,
  type KioskPolicy,
} from './Kiosk.ts';

const machineFile = '/etc/watchpoint/desktop-profiles.json';
const userFile = '/tmp/screen2.json';

const key = (k: string, modifiers: Partial<Omit<KeyInput, 'type' | 'key'>> = {}): KeyInput => ({
  type: 'keyDown',
  key: k,
  control: false,
  alt: false,
  shift: false,
  meta: false,
  ...modifiers,
});
const exitCombo = () => key('K', { control: true, alt: true, shift: true });

function guard(
  options: {
    policy?: Partial<KioskPolicy>;
    verify?: 'ok' | 'denied' | 'unreachable';
    platform?: 'win32' | 'linux' | 'darwin';
  } = {},
) {
  const state = { now: 1_000, prompts: 0, quits: 0, checks: [] as string[] };
  const policy: KioskPolicy = {
    profileId: 'p1',
    route: undefined,
    windows: [],
    exitSequence: ['Ctrl+Alt+Shift+K', 'Ctrl+Alt+Shift+K', 'Ctrl+Alt+Shift+K'].map(parseCombo),
    ...options.policy,
  };
  const kiosk = new KioskGuard({
    policy,
    platform: options.platform ?? 'win32',
    verifyAdministrator: (login) => {
      state.checks.push(login);
      return Promise.resolve(options.verify ?? 'ok');
    },
    showExitPrompt: () => state.prompts++,
    quit: () => state.quits++,
    now: () => state.now,
  });
  return { kiosk, state };
}

describe('kiosk policy', () => {
  it('DSK-U-033 reads the kiosk section; the machine-wide file wins over --profile-file', () => {
    const files = memoryJsonFiles({
      [machineFile]: {
        profiles: [],
        kiosk: {
          enabled: true,
          profileId: 'site',
          route: '/alarms',
          windows: [{ monitor: 1, route: '/synoptics/s1' }],
        },
      },
      [userFile]: { kiosk: { enabled: false, profileId: 'other' } },
    });
    const policy = readKioskPolicy(files, { machineFile, policyFiles: [userFile, machineFile] });
    expect(policy).toMatchObject({
      profileId: 'site',
      route: '/alarms',
      windows: [{ monitor: 1, route: '/synoptics/s1' }],
    });
    expect(policy?.exitSequence).toHaveLength(3);
  });

  it('DSK-U-033 a --profile-file can turn kiosk mode on, never off; invalid sections are ignored', () => {
    const warnings: string[] = [];
    const on = memoryJsonFiles({
      [userFile]: { kiosk: { enabled: true, profileId: 'p2', exitSequence: ['Ctrl+F10'] } },
    });
    expect(readKioskPolicy(on, { machineFile, policyFiles: [userFile, machineFile] })?.exitSequence).toEqual([
      { key: 'f10', control: true, alt: false, shift: false, meta: false },
    ]);
    const invalid = memoryJsonFiles({
      [machineFile]: { kiosk: { enabled: true, profileId: 'p', route: 'javascript:alert(1)' } },
    });
    expect(
      readKioskPolicy(invalid, { machineFile, policyFiles: [machineFile], warn: (m) => warnings.push(m) }),
    ).toBeUndefined();
    expect(warnings).toHaveLength(1);
    expect(readKioskPolicy(memoryJsonFiles(), { machineFile, policyFiles: [machineFile] })).toBeUndefined();
  });
});

describe('kiosk guard', () => {
  it('DSK-U-033 windows are full screen without frame, menu, minimise or close', () => {
    expect(guard().kiosk.windowOptions()).toEqual({
      kiosk: true,
      fullscreen: true,
      frame: false,
      autoHideMenuBar: true,
      minimizable: false,
      closable: false,
    });
  });

  it('DSK-U-033 quit and close shortcuts are swallowed; ordinary keys pass', () => {
    const { kiosk } = guard();
    expect(kiosk.onInput(key('F4', { alt: true }))).toBe(true);
    expect(kiosk.onInput(key('q', { control: true }))).toBe(true);
    expect(kiosk.onInput(key('w', { control: true }))).toBe(true);
    expect(kiosk.onInput(key('F11'))).toBe(true);
    expect(kiosk.onInput(key('a'))).toBe(false);
    expect(kiosk.onInput(key('Enter'))).toBe(false);
    expect(kiosk.onInput({ ...key('F4', { alt: true }), type: 'keyUp' })).toBe(false);
    const mac = guard({ platform: 'darwin' }).kiosk;
    expect(mac.onInput(key('q', { meta: true }))).toBe(true);
    expect(mac.onInput(key('h', { meta: true }))).toBe(true);
    expect(kiosk.canClose()).toBe(false);
    expect(kiosk.canQuit()).toBe(false);
  });

  it('DSK-U-033 the exit sequence only opens the prompt; it must be complete and quick', () => {
    const { kiosk, state } = guard();
    kiosk.onInput(exitCombo());
    kiosk.onInput(exitCombo());
    kiosk.onInput(key('x')); // Breaks the sequence.
    kiosk.onInput(exitCombo());
    expect(state.prompts).toBe(0);
    kiosk.onInput(exitCombo());
    state.now += 3_500; // Too slow.
    kiosk.onInput(exitCombo());
    expect(state.prompts).toBe(0);
    kiosk.onInput(key('Control', { control: true })); // Modifiers alone neither advance nor reset.
    expect(kiosk.onInput(exitCombo())).toBe(true);
    expect(kiosk.onInput(exitCombo())).toBe(true);
    expect(state.prompts).toBe(1);
    expect(state.quits).toBe(0);
    expect(kiosk.canQuit()).toBe(false);
  });

  it('DSK-U-033 leaving requires the node to confirm an administrator', async () => {
    const denied = guard({ verify: 'denied' });
    expect(await denied.kiosk.attemptExit('operator', 'x')).toBe('denied');
    expect(denied.state.quits).toBe(0);
    expect(denied.kiosk.canQuit()).toBe(false);

    const offline = guard({ verify: 'unreachable' });
    expect(await offline.kiosk.attemptExit('admin', 'secret')).toBe('unreachable');
    expect(offline.kiosk.canClose()).toBe(false);

    const allowed = guard({ verify: 'ok' });
    expect(await allowed.kiosk.attemptExit('admin', 'secret')).toBe('ok');
    expect(allowed.state.checks).toEqual(['admin']);
    expect(allowed.state.quits).toBe(1);
    expect(allowed.kiosk.canQuit()).toBe(true);
    expect(allowed.kiosk.canClose()).toBe(true);
  });

  it('DSK-U-033 five wrong passwords lock the prompt for a minute', async () => {
    const { kiosk, state } = guard({ verify: 'denied' });
    for (let i = 0; i < 4; i++) {
      expect(await kiosk.attemptExit('admin', 'wrong')).toBe('denied');
    }
    expect(await kiosk.attemptExit('admin', 'wrong')).toBe('locked');
    expect(await kiosk.attemptExit('admin', 'wrong')).toBe('locked');
    expect(state.checks).toHaveLength(5); // Not even asked while locked.
    state.now += 60_001;
    expect(await kiosk.attemptExit('admin', 'wrong')).toBe('denied');
  });
});

describe('kiosk administrator check', () => {
  it('DSK-U-033 asks the shown node; only 204 allows leaving', async () => {
    const calls: Array<{ url: string; body: string }> = [];
    const answer = (status: number | Error) => (url: string, init: { body: string }) => {
      calls.push({ url, body: init.body });
      return status instanceof Error ? Promise.reject(status) : Promise.resolve({ status });
    };
    expect(await checkAdministrator(answer(204), 'https://wp1.site:8443', 'admin', 'pw')).toBe('ok');
    expect(calls[0]).toEqual({
      url: 'https://wp1.site:8443/api/v1/workstations/kiosk-exit-check',
      body: JSON.stringify({ login: 'admin', password: 'pw' }),
    });
    expect(await checkAdministrator(answer(403), 'https://wp1.site:8443', 'op', 'pw')).toBe('denied');
    expect(await checkAdministrator(answer(401), 'https://wp1.site:8443', 'x', 'pw')).toBe('denied');
    expect(await checkAdministrator(answer(200), 'https://wp1.site:8443', 'admin', 'pw')).toBe('unreachable');
    expect(await checkAdministrator(answer(new Error('down')), 'https://wp1.site:8443', 'a', 'b')).toBe('unreachable');
    expect(await checkAdministrator(answer(204), undefined, 'admin', 'pw')).toBe('unreachable');
    expect(calls).toHaveLength(5);
  });
});

describe('crash recovery', () => {
  function recovery() {
    const calls: string[] = [];
    const clock = { now: 0 };
    const crash = new CrashRecovery({
      reload: () => calls.push('reload'),
      notice: () => calls.push('notice'),
      giveUp: () => calls.push('giveUp'),
      now: () => clock.now,
    });
    return { crash, calls, clock };
  }

  it('DSK-U-034 a crashed renderer is reloaded with a notice; a clean exit is not', () => {
    const { crash, calls } = recovery();
    crash.onGone({ reason: 'clean-exit' });
    expect(calls).toEqual([]);
    crash.onGone({ reason: 'crashed' });
    expect(calls).toEqual(['reload', 'notice']);
    crash.onGone({ reason: 'oom' });
    expect(calls).toEqual(['reload', 'notice', 'reload', 'notice']);
  });

  it('DSK-U-034 a crash loop stops reloading and shows the error page; it resets after a minute', () => {
    const { crash, calls, clock } = recovery();
    for (let i = 0; i < 4; i++) {
      crash.onGone({ reason: 'crashed' });
      clock.now += 1_000;
    }
    expect(calls.filter((call) => call === 'reload')).toHaveLength(3);
    expect(calls.at(-1)).toBe('giveUp');
    clock.now += 60_000;
    crash.onGone({ reason: 'crashed' });
    expect(calls.at(-1)).toBe('notice');
  });
});
