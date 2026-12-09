import { describe, expect, it } from 'vitest';
import { failover, selectReachable, type Probe } from '../connect/Failover.ts';
import { memoryJsonFiles } from '../system/files.ts';
import { desktopAppUrl, isAllowedNodeUrl } from './profile.ts';
import { ProfileStore, ReadOnlyProfileError } from './ProfileStore.ts';

let counter = 0;
const newId = () => `00000000-0000-4000-8000-${String(++counter).padStart(12, '0')}`;
const fp = 'AB'.repeat(32);

function store(files = memoryJsonFiles(), policyFiles: string[] = []) {
  return new ProfileStore({
    files,
    userFile: '/u/profiles.json',
    policyFiles,
    newId,
    now: () => new Date('2026-12-09T10:00:00Z'),
  });
}

describe('ProfileStore', () => {
  it('DSK-U-001 CRUD persisted to the user file', () => {
    const files = memoryJsonFiles();
    const profiles = store(files);
    const added = profiles.add({
      name: 'Main site',
      urls: ['https://wp1.site.local:8443'],
      trustMode: 'pinnedCa',
      caFingerprintSha256: 'ab:'.repeat(31) + 'ab',
    });
    expect(added.caFingerprintSha256).toBe(fp);
    expect(
      store(files)
        .list()
        .map((p) => p.name),
    ).toEqual(['Main site']);

    profiles.update(added.id, { name: 'Renamed' });
    profiles.touch(added.id, 'operator1');
    const reloaded = store(files).get(added.id);
    expect(reloaded).toMatchObject({ name: 'Renamed', lastLogin: 'operator1', lastUsedAt: '2026-12-09T10:00:00.000Z' });

    profiles.remove(added.id);
    expect(store(files).list()).toEqual([]);
  });

  it('DSK-U-001 rejects invalid profiles (bad fingerprint, no URL, other schemes)', () => {
    const profiles = store();
    expect(() =>
      profiles.add({ name: 'x', urls: ['https://a'], trustMode: 'pinnedCa', caFingerprintSha256: 'zz' }),
    ).toThrow();
    expect(() => profiles.add({ name: 'x', urls: [], trustMode: 'system' })).toThrow();
    expect(() => profiles.add({ name: 'x', urls: ['file:///etc/passwd'], trustMode: 'system' })).toThrow();
  });

  it('DSK-U-001 policy-file profiles are merged read-only and win over user entries with the same id', () => {
    const policyId = '11111111-1111-4111-8111-111111111111';
    const files = memoryJsonFiles({
      '/u/profiles.json': {
        version: 1,
        profiles: [{ id: policyId, name: 'User copy', urls: ['https://u.local'], trustMode: 'system' }],
        usage: {},
      },
      '/cli/profiles.json': {
        profiles: [{ id: policyId, name: 'HQ', urls: ['https://hq.local'], trustMode: 'system' }],
      },
      '/etc/watchpoint/desktop-profiles.json': {
        profiles: [
          { id: policyId, name: 'Ignored duplicate', urls: ['https://dup.local'], trustMode: 'system' },
          { name: 'Plant', urls: ['https://plant.local'], trustMode: 'pinnedCa', caFingerprintSha256: fp },
        ],
      },
      '/broken.json': { profiles: [{ name: 'no urls' }] },
    });
    const warnings: string[] = [];
    const profiles = new ProfileStore({
      files,
      userFile: '/u/profiles.json',
      policyFiles: ['/cli/profiles.json', '/etc/watchpoint/desktop-profiles.json', '/broken.json', '/missing.json'],
      newId,
      warn: (m) => warnings.push(m),
    });
    const list = profiles.list();
    expect(list.map((p) => [p.name, p.readOnly ?? false])).toEqual([
      ['HQ', true],
      ['Plant', true],
    ]);
    expect(warnings).toEqual(['ignoring invalid policy file /broken.json']);
    const plant = list[1];
    expect(plant?.id).toMatch(/^[0-9a-f-]{36}$/);
    // The derived id is stable across restarts.
    expect(
      new ProfileStore({
        files,
        userFile: '/u/profiles.json',
        policyFiles: ['/etc/watchpoint/desktop-profiles.json'],
        newId,
      }).list()[1]?.id,
    ).toBe(plant?.id);

    expect(() => profiles.update(policyId, { name: 'x' })).toThrow(ReadOnlyProfileError);
    expect(() => profiles.remove(policyId)).toThrow(ReadOnlyProfileError);
    profiles.touch(policyId, 'op');
    expect(profiles.get(policyId)).toMatchObject({ name: 'HQ', lastLogin: 'op' });
  });

  it('DSK-U-001 an unreadable user file starts empty with a warning', () => {
    const files = memoryJsonFiles({ '/u/profiles.json': { version: 9 } });
    const warnings: string[] = [];
    const profiles = new ProfileStore({
      files,
      userFile: '/u/profiles.json',
      policyFiles: [],
      newId,
      warn: (m) => warnings.push(m),
    });
    expect(profiles.list()).toEqual([]);
    expect(warnings).toHaveLength(1);
  });
});

describe('failover', () => {
  const urls = ['https://wp1', 'https://wp2', 'https://wp3'];
  const probeWith =
    (up: string[], calls: string[] = []): Probe =>
    (url) => {
      calls.push(url);
      return up.includes(url) ? Promise.resolve({ nodeName: url }) : Promise.reject(new Error('down'));
    };

  it('DSK-U-002 tries the URLs in priority order and takes the first that answers', async () => {
    const calls: string[] = [];
    expect(await selectReachable(urls, probeWith(['https://wp2', 'https://wp3'], calls))).toMatchObject({
      url: 'https://wp2',
      index: 1,
    });
    expect(calls).toEqual(['https://wp1', 'https://wp2']);
    expect(await selectReachable(urls, probeWith([]))).toBeUndefined();
  });

  it('DSK-U-002 failover starts after the current node and wraps around, current one last', async () => {
    const calls: string[] = [];
    expect(await failover(urls, 1, probeWith(['https://wp1', 'https://wp2'], calls))).toMatchObject({
      url: 'https://wp1',
      index: 0,
    });
    expect(calls).toEqual(['https://wp3', 'https://wp1']);
    const again: string[] = [];
    expect(await failover(urls, 2, probeWith(['https://wp3'], again))).toMatchObject({ index: 2 });
    expect(again).toEqual(['https://wp1', 'https://wp2', 'https://wp3']);
  });

  it('DSK-U-002 skips URLs the shell may not use', async () => {
    const calls: string[] = [];
    const mixed = ['http://wp1.site', 'https://wp2'];
    expect(
      await selectReachable(mixed, probeWith(mixed, calls), { allowed: (u) => isAllowedNodeUrl(u, false) }),
    ).toMatchObject({ index: 1 });
    expect(calls).toEqual(['https://wp2']);
  });
});

describe('development connections', () => {
  it('DSK-U-019 development allows http://localhost only; production refuses http', () => {
    for (const url of ['http://localhost:5080', 'http://127.0.0.1:5080', 'http://[::1]:5080']) {
      expect(isAllowedNodeUrl(url, true)).toBe(true);
      expect(isAllowedNodeUrl(url, false)).toBe(false);
    }
    expect(isAllowedNodeUrl('http://wp1.site.local', true)).toBe(false);
    expect(isAllowedNodeUrl('http://localhost.evil.com', true)).toBe(false);
    expect(isAllowedNodeUrl('https://wp1.site.local:8443', false)).toBe(true);
    expect(isAllowedNodeUrl('https://user:pw@wp1.site.local', false)).toBe(false);
    expect(isAllowedNodeUrl('file:///etc', true)).toBe(false);
    expect(isAllowedNodeUrl('not a url', true)).toBe(false);
  });

  it('DSK-U-002 the main window loads /app/desktop/ with the profile id', () => {
    expect(desktopAppUrl('https://wp1.site.local:8443', 'p1')).toBe(
      'https://wp1.site.local:8443/app/desktop/?profile=p1',
    );
    expect(desktopAppUrl('https://wp1.site.local:8443/ignored/path', 'p1')).toBe(
      'https://wp1.site.local:8443/app/desktop/?profile=p1',
    );
  });
});
