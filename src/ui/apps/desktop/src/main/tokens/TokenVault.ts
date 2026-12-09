import { z } from 'zod';
import type { JsonFiles } from '../system/files.ts';

/** The part of Electron's `safeStorage` the vault uses. */
export interface SafeStorageLike {
  isEncryptionAvailable(): boolean;
  encryptString(plainText: string): Buffer;
  decryptString(encrypted: Buffer): string;
  /** Linux only: `basic_text` means a hard-coded key, i.e. no real protection. */
  getSelectedStorageBackend?(): string;
}

const vaultFileSchema = z.object({ version: z.literal(1), entries: z.record(z.string(), z.string()) });

/**
 * Refresh tokens per (profile, user key), encrypted with the OS secret store through `safeStorage`
 * (DPAPI, Keychain, libsecret/kwallet) in `userData/tokens.bin` (spec DSK §7, DSK-U-013). Without real
 * encryption (no keyring, or Chromium's `basic_text` fallback on Linux) tokens are kept in memory only.
 */
export class TokenVault {
  readonly persistent: boolean;
  private readonly memory = new Map<string, string>();
  private readonly options: {
    safeStorage: SafeStorageLike;
    files: JsonFiles;
    file: string;
    warn?: (message: string) => void;
  };

  constructor(options: {
    safeStorage: SafeStorageLike;
    files: JsonFiles;
    file: string;
    warn?: (message: string) => void;
  }) {
    this.options = options;
    const backend = options.safeStorage.getSelectedStorageBackend?.();
    this.persistent = options.safeStorage.isEncryptionAvailable() && backend !== 'basic_text' && backend !== 'unknown';
    if (!this.persistent) {
      options.warn?.('tokens: no secure storage available; refresh tokens are not persisted');
    }
  }

  load(profileId: string, userKey: string): string | undefined {
    const key = entryKey(profileId, userKey);
    if (!this.persistent) {
      return this.memory.get(key);
    }
    const encrypted = this.read()[key];
    if (encrypted === undefined) {
      return undefined;
    }
    try {
      return this.options.safeStorage.decryptString(Buffer.from(encrypted, 'base64'));
    } catch {
      // The OS key changed (other user, reinstalled keyring): the token is useless, forget it.
      this.options.warn?.('tokens: a stored token could not be decrypted and was removed');
      this.write(key, undefined);
      return undefined;
    }
  }

  /** Stores, or with `undefined` removes, the token. */
  save(profileId: string, userKey: string, token: string | undefined): void {
    const key = entryKey(profileId, userKey);
    if (!this.persistent) {
      if (token === undefined) {
        this.memory.delete(key);
      } else {
        this.memory.set(key, token);
      }
      return;
    }
    this.write(key, token === undefined ? undefined : this.options.safeStorage.encryptString(token).toString('base64'));
  }

  /** Forgets every token of a removed profile. */
  removeProfile(profileId: string): void {
    const prefix = `${profileId}\n`;
    for (const key of [...this.memory.keys()].filter((k) => k.startsWith(prefix))) {
      this.memory.delete(key);
    }
    if (this.persistent) {
      const entries = Object.fromEntries(Object.entries(this.read()).filter(([key]) => !key.startsWith(prefix)));
      this.options.files.write(this.options.file, { version: 1, entries });
    }
  }

  private read(): Record<string, string> {
    const parsed = vaultFileSchema.safeParse(this.options.files.read(this.options.file));
    return parsed.success ? parsed.data.entries : {};
  }

  private write(key: string, encrypted: string | undefined): void {
    const entries = Object.fromEntries(Object.entries(this.read()).filter(([existing]) => existing !== key));
    if (encrypted !== undefined) {
      entries[key] = encrypted;
    }
    this.options.files.write(this.options.file, { version: 1, entries });
  }
}

const entryKey = (profileId: string, userKey: string) => `${profileId}\n${userKey}`;
