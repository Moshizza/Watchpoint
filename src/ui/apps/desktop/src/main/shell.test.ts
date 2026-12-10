import { randomUUID } from 'node:crypto';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type { Probe } from './connect/Failover.ts';
import { ProfileStore } from './profiles/ProfileStore.ts';
import { Shell, type LocalPage } from './Shell.ts';
import { memoryJsonFiles } from './system/files.ts';
import { ProbeError, type ProbeResult } from './trust/TrustProbe.ts';
import { caA } from './trust/fixtures.ts';
import { TrustPrompts } from './trust/TrustPrompts.ts';

const pin = 'AB'.repeat(32);

function setup(
  options: {
    up?: Set<string>;
    site?: (url: string) => Promise<ProbeResult>;
    developmentUrl?: string;
    kiosk?: { profileId: string; route?: string };
  } = {},
) {
  const up = options.up ?? new Set<string>();
  const loads: string[] = [];
  const removedTokens: string[] = [];
  const profiles = new ProfileStore({
    files: memoryJsonFiles(),
    userFile: 'profiles.json',
    policyFiles: [],
    newId: randomUUID,
  });
  const probeNode: Probe = (url) =>
    up.has(url) ? Promise.resolve({ siteName: 'Site' }) : Promise.reject(new Error('down'));
  const shell = new Shell({
    profiles,
    tokens: { removeProfile: (id) => removedTokens.push(id) },
    prompts: new TrustPrompts({ newId: randomUUID }),
    window: {
      loadRemote: (url) => {
        loads.push(url);
        return Promise.resolve();
      },
      loadLocal: (page: LocalPage) => {
        loads.push(`app://local/${page}`);
        return Promise.resolve();
      },
      setInsecureFlag: () => undefined,
    },
    probeNode,
    probeSite: options.site ?? (() => Promise.reject(new ProbeError('unreachable'))),
    timers: {
      setTimeout: (cb, ms) => setTimeout(cb, ms),
      clearTimeout: (h) => clearTimeout(h as never),
      now: () => Date.now(),
    },
    development: true,
    developmentUrl: options.developmentUrl,
    kiosk: options.kiosk,
  });
  return { shell, profiles, loads, up, removedTokens };
}

describe('start-up flow (DSK §4.2)', () => {
  beforeEach(() => {
    vi.useFakeTimers();
  });
  afterEach(() => {
    vi.useRealTimers();
  });

  it('DSK-U-002 shows the profiles page without a profile', async () => {
    const { shell, loads } = setup();
    await shell.start();
    expect(loads).toEqual(['app://local/profiles']);
    expect(shell.senderContext()).toEqual({ profileId: undefined, expectedOrigin: 'app://local' });
  });

  it('DSK-U-002 loads the node UI of the first reachable URL of the last used profile', async () => {
    const { shell, profiles, loads } = setup({ up: new Set(['https://wp2.site:8443']) });
    const profile = profiles.add({
      name: 'A',
      urls: ['https://wp1.site:8443', 'https://wp2.site:8443'],
      trustMode: 'system',
    });
    await shell.start();
    expect(loads).toEqual([`https://wp2.site:8443/app/desktop/?profile=${profile.id}`]);
    expect(shell.senderContext()).toEqual({ profileId: profile.id, expectedOrigin: 'https://wp2.site:8443' });
    expect(profiles.get(profile.id)?.lastUsedAt).toBeDefined();
  });

  it('DSK-U-017 goes offline, retries every 10 s and loads the node once it answers', async () => {
    const { shell, profiles, loads, up } = setup();
    const profile = profiles.add({ name: 'A', urls: ['https://wp1.site'], trustMode: 'system' });
    await shell.start();
    expect(loads).toEqual(['app://local/offline']);
    expect(shell.offlineState().retry?.nextAttemptAt).toBeDefined();
    up.add('https://wp1.site');
    await vi.advanceTimersByTimeAsync(10_000);
    expect(loads.at(-1)).toBe(`https://wp1.site/app/desktop/?profile=${profile.id}`);
  });

  it('DSK-U-002 fails over to the next URL only for the window profile', async () => {
    const { shell, profiles, loads, up } = setup({ up: new Set(['https://wp1.site', 'https://wp2.site']) });
    const profile = profiles.add({ name: 'A', urls: ['https://wp1.site', 'https://wp2.site'], trustMode: 'system' });
    await shell.start();
    await shell.failover(randomUUID());
    expect(loads).toHaveLength(1);
    up.delete('https://wp1.site');
    await shell.failover(profile.id);
    expect(loads.at(-1)).toBe(`https://wp2.site/app/desktop/?profile=${profile.id}`);
  });

  it('DSK-U-005 shows the blocking trust page when the pinned CA changed', async () => {
    const { shell, profiles, loads } = setup();
    const profile = profiles.add({
      name: 'A',
      urls: ['https://wp1.site'],
      trustMode: 'pinnedCa',
      caFingerprintSha256: pin,
    });
    const started = shell.start();
    shell.pinMismatch({
      profileId: profile.id,
      hostname: 'wp1.site',
      reason: 'pinNotInChain',
      expected: pin,
      presented: 'CD'.repeat(32),
    });
    await started;
    expect(loads).toEqual(['app://local/trust']);
    expect(shell.trustModel()).toMatchObject({ kind: 'changed', profileName: 'A' });
    expect(shell.trustModel()).not.toHaveProperty('promptId');
    expect(shell.offlineState().retry).toBeUndefined();
  });

  it('DSK-U-003 adds a site: prompt, accept once, connect with the pin', async () => {
    const site = (): Promise<ProbeResult> =>
      Promise.resolve({
        trust: 'prompt',
        siteName: 'Plant',
        caCertificatePem: caA,
        fingerprint: pin,
        formattedFingerprint: 'AB',
      });
    const { shell, profiles, loads } = setup({ site, up: new Set(['https://wp1.site']) });
    expect(await shell.probe('https://wp1.site/some/path')).toEqual({ kind: 'trust' });
    expect(loads).toEqual(['app://local/trust']);
    const model = shell.trustModel();
    if (model?.kind !== 'prompt') {
      throw new Error('expected a prompt');
    }
    expect(await shell.acceptTrust(model.promptId, 'Plant')).toEqual({ ok: true });
    expect(await shell.acceptTrust(model.promptId, 'Plant')).toEqual({ ok: false });
    const [stored] = profiles.list();
    expect(stored).toMatchObject({
      name: 'Plant',
      urls: ['https://wp1.site'],
      trustMode: 'pinnedCa',
      caFingerprintSha256: pin,
    });
    expect(loads.at(-1)).toBe(`https://wp1.site/app/desktop/?profile=${stored?.id ?? ''}`);
  });

  it('DSK-U-019 refuses URLs the shell may not use and reports probe errors', async () => {
    const { shell } = setup();
    expect(await shell.probe('http://wp1.site')).toEqual({ kind: 'error', code: 'invalidUrl' });
    expect(await shell.probe('https://user:pw@wp1.site')).toEqual({ kind: 'error', code: 'invalidUrl' });
    expect(await shell.probe('https://wp1.site')).toEqual({ kind: 'error', code: 'unreachable' });
  });

  it('DSK-U-001 removing the active profile drops its tokens and returns to the profiles page', async () => {
    const { shell, profiles, loads, removedTokens } = setup({ up: new Set(['https://wp1.site']) });
    const profile = profiles.add({ name: 'A', urls: ['https://wp1.site'], trustMode: 'system' });
    await shell.start();
    shell.remove(profile.id);
    await vi.advanceTimersByTimeAsync(0);
    expect(removedTokens).toEqual([profile.id]);
    expect(loads.at(-1)).toBe('app://local/profiles');
    expect(shell.activeOrigin()).toBeUndefined();
  });

  it('DSK-U-019 development: starts on WATCHPOINT_DEV_URL over plain HTTP to loopback', async () => {
    const { shell, profiles, loads } = setup({
      up: new Set(['http://localhost:5080']),
      developmentUrl: 'http://localhost:5080',
    });
    await shell.start();
    const [profile] = profiles.list();
    expect(profile).toMatchObject({ name: 'Development', urls: ['http://localhost:5080'], trustMode: 'system' });
    expect(loads).toEqual([`http://localhost:5080/app/desktop/?profile=${profile?.id ?? ''}`]);
  });
});

describe('kiosk mode (DSK §12)', () => {
  it('DSK-U-033 shows the kiosk profile at its route and refuses other profiles and new sites', async () => {
    const kiosk = { profileId: '', route: '/alarms' };
    const { shell, profiles, loads, removedTokens } = setup({
      up: new Set(['https://wp1.site:8443', 'https://other:8443']),
      kiosk,
    });
    const wall = profiles.add({ name: 'Wall', urls: ['https://wp1.site:8443'], trustMode: 'system' });
    const other = profiles.add({ name: 'Other', urls: ['https://other:8443'], trustMode: 'system' });
    profiles.touch(other.id); // Last used: ignored in kiosk mode.
    kiosk.profileId = wall.id;

    await shell.start();
    expect(loads).toEqual([`https://wp1.site:8443/app/desktop/?profile=${wall.id}#/alarms`]);

    await shell.connect(other.id);
    shell.remove(wall.id);
    expect(await shell.probe('https://new.site:8443')).toEqual({ kind: 'error', code: 'invalidUrl' });
    expect(loads).toHaveLength(1);
    expect(removedTokens).toEqual([]);
    expect(shell.activeProfile()?.id).toBe(wall.id);
  });

  it('DSK-U-033 a kiosk profile that is not provisioned shows the offline page, never the site list', async () => {
    const { shell, loads } = setup({ kiosk: { profileId: 'missing' } });
    await shell.start();
    expect(loads).toEqual(['app://local/offline']);
  });
});

describe('workstation enrolment target (DSK §11)', () => {
  it('DSK-U-031 enrolment talks to the node shown, else the first reachable node of the active profile', async () => {
    const { shell, profiles } = setup({ up: new Set(['https://wp2.site:8443']) });
    expect(await shell.activeNodeOrigin()).toBeUndefined();
    const profile = profiles.add({
      name: 'A',
      urls: ['https://wp1.site:8443', 'https://wp2.site:8443'],
      trustMode: 'system',
    });
    await shell.connect(profile.id);
    expect(await shell.activeNodeOrigin()).toBe('https://wp2.site:8443');
    await shell.showPage('about');
    expect(await shell.activeNodeOrigin()).toBe('https://wp2.site:8443');
  });
});
