import { describe, expect, it } from 'vitest';
import { redact, rotate } from '../log/redact.ts';
import { memoryJsonFiles } from '../system/files.ts';
import { clientInstanceId } from '../system/InstanceId.ts';
import { TokenVault, type SafeStorageLike } from './TokenVault.ts';

/** A reversible fake of safeStorage that never outputs the plain text. */
function fakeSafeStorage(available = true, backend?: string): SafeStorageLike & { calls: number } {
  const store = {
    calls: 0,
    isEncryptionAvailable: () => available,
    encryptString: (plain: string) => {
      store.calls++;
      return Buffer.from(`enc:${Buffer.from(plain).reverse().toString('hex')}`);
    },
    decryptString: (encrypted: Buffer) => {
      const text = encrypted.toString();
      if (!text.startsWith('enc:')) {
        throw new Error('bad key');
      }
      return Buffer.from(text.slice(4), 'hex').reverse().toString();
    },
    ...(backend === undefined ? {} : { getSelectedStorageBackend: () => backend }),
  };
  return store;
}

describe('token vault', () => {
  it('DSK-U-013 encrypts with safeStorage per profile and user key; nothing in clear on disk', () => {
    const files = memoryJsonFiles();
    const safe = fakeSafeStorage();
    const vault = new TokenVault({ safeStorage: safe, files, file: '/u/tokens.bin' });
    expect(vault.persistent).toBe(true);
    vault.save('p1', 'session', 'refresh-secret-1');
    vault.save('p2', 'session', 'refresh-secret-2');
    expect(safe.calls).toBe(2);
    expect(files.data.get('/u/tokens.bin')).not.toContain('refresh-secret');
    const reopened = new TokenVault({ safeStorage: safe, files, file: '/u/tokens.bin' });
    expect(reopened.load('p1', 'session')).toBe('refresh-secret-1');
    expect(reopened.load('p2', 'session')).toBe('refresh-secret-2');
    expect(reopened.load('p1', 'other')).toBeUndefined();
    reopened.save('p1', 'session', undefined);
    expect(reopened.load('p1', 'session')).toBeUndefined();
    reopened.removeProfile('p2');
    expect(reopened.load('p2', 'session')).toBeUndefined();
  });

  it('DSK-U-013 tokens are not persisted without secure storage (no keyring, or basic_text)', () => {
    for (const safe of [fakeSafeStorage(false), fakeSafeStorage(true, 'basic_text')]) {
      const files = memoryJsonFiles();
      const warnings: string[] = [];
      const vault = new TokenVault({ safeStorage: safe, files, file: '/u/tokens.bin', warn: (m) => warnings.push(m) });
      expect(vault.persistent).toBe(false);
      vault.save('p1', 'session', 'refresh-secret');
      expect(vault.load('p1', 'session')).toBe('refresh-secret');
      expect(files.data.size).toBe(0);
      expect(new TokenVault({ safeStorage: safe, files, file: '/u/tokens.bin' }).load('p1', 'session')).toBeUndefined();
      expect(warnings).toHaveLength(1);
    }
    expect(
      new TokenVault({ safeStorage: fakeSafeStorage(true, 'gnome_libsecret'), files: memoryJsonFiles(), file: 'f' })
        .persistent,
    ).toBe(true);
  });

  it('DSK-U-013 an undecryptable token is dropped', () => {
    const files = memoryJsonFiles({
      '/u/tokens.bin': { version: 1, entries: { 'p1\nsession': Buffer.from('garbage').toString('base64') } },
    });
    const vault = new TokenVault({ safeStorage: fakeSafeStorage(), files, file: '/u/tokens.bin' });
    expect(vault.load('p1', 'session')).toBeUndefined();
    expect(files.data.get('/u/tokens.bin')).toBe(JSON.stringify({ version: 1, entries: {} }));
  });
});

describe('client instance id', () => {
  it('DSK-U-014 generated once and persisted', () => {
    const files = memoryJsonFiles();
    let n = 0;
    const newId = () => `00000000-0000-4000-8000-00000000000${++n}`;
    const first = clientInstanceId(files, '/u/instance.json', newId);
    expect(clientInstanceId(files, '/u/instance.json', newId)).toBe(first);
    expect(n).toBe(1);
    // A damaged file gets a new id.
    files.data.set('/u/instance.json', '{"clientInstanceId":"nope"}');
    expect(clientInstanceId(files, '/u/instance.json', newId)).not.toBe(first);
  });
});

describe('shell log', () => {
  it('DSK-U-015 log lines never contain tokens or query strings', () => {
    const jwt = 'eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxIn0.c2lnbmF0dXJl';
    const lines = [
      `loading https://wp1.site.local:8443/app/desktop/?profile=p1&token=${jwt}#frag`,
      'GET https://wp1/api/v1/auth/refresh?refreshToken=abc123 failed',
      `Authorization: Bearer ${jwt}`,
      '{"refreshToken":"r-secret","accessToken": "a-secret","user":"op"}',
      `saved token=t-secret for p1; password: hunter2`,
      jwt,
    ];
    const output = lines.map(redact).join('\n');
    for (const secret of ['abc123', 'r-secret', 'a-secret', 't-secret', 'hunter2', 'profile=p1', 'frag', jwt]) {
      expect(output).not.toContain(secret);
    }
    expect(redact(lines[0] ?? '')).toBe('loading https://wp1.site.local:8443/app/desktop/?[redacted]');
    expect(output).toContain('"user":"op"');
    expect(redact('node reached https://wp1.site.local:8443')).toBe('node reached https://wp1.site.local:8443');
  });

  it('DSK-U-015 rotation keeps 5 files', () => {
    const existing = new Set(['/l/shell.log', '/l/shell.1.log', '/l/shell.2.log', '/l/shell.3.log', '/l/shell.4.log']);
    const moves: string[] = [];
    rotate('/l/shell.log', {
      exists: (p) => existing.has(p),
      rename: (a, b) => {
        moves.push(`${a}>${b}`);
        existing.delete(a);
        existing.add(b);
      },
      remove: (p) => {
        moves.push(`rm ${p}`);
        existing.delete(p);
      },
    });
    expect(moves).toEqual([
      'rm /l/shell.4.log',
      '/l/shell.3.log>/l/shell.4.log',
      '/l/shell.2.log>/l/shell.3.log',
      '/l/shell.1.log>/l/shell.2.log',
      '/l/shell.log>/l/shell.1.log',
    ]);
  });
});
