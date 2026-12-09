import { z } from 'zod';
import type { JsonFiles } from '../system/files.ts';
import { siteProfileSchema, type NewSiteProfile, type SiteProfile } from './profile.ts';

const userFileSchema = z.object({
  version: z.literal(1),
  profiles: z.array(siteProfileSchema),
  /** Last use of policy profiles, which are read-only. */
  usage: z
    .record(z.string(), z.object({ lastUsedAt: z.string().optional(), lastLogin: z.string().optional() }))
    .default({}),
});
type UserFile = z.infer<typeof userFileSchema>;

const policyFileSchema = z.object({
  profiles: z.array(siteProfileSchema.partial({ id: true }).omit({ lastUsedAt: true, lastLogin: true })).default([]),
});

export class ReadOnlyProfileError extends Error {
  constructor(id: string) {
    super(`profile ${id} is provisioned by a policy file and cannot be changed`);
  }
}

export interface ProfileStoreOptions {
  files: JsonFiles;
  /** `userData/profiles.json`. */
  userFile: string;
  /** Policy files merged read-only, in priority order (`--profile-file`, then the machine-wide file). */
  policyFiles: readonly string[];
  newId: () => string;
  now?: () => Date;
  /** Reports unreadable or invalid files (never their content). */
  warn?: (message: string) => void;
}

/** Site profiles: the user's own list plus read-only entries from policy files (spec DSK §4.1, DSK-U-001). */
export class ProfileStore {
  private readonly options: ProfileStoreOptions;
  private user: UserFile;
  private readonly policy: SiteProfile[];

  constructor(options: ProfileStoreOptions) {
    this.options = options;
    this.user = this.readUser();
    this.policy = this.readPolicy();
  }

  /** Every profile, policy entries first; a policy entry hides a user entry with the same id. */
  list(): SiteProfile[] {
    const policyIds = new Set(this.policy.map((profile) => profile.id));
    const policy = this.policy.map((profile) => ({ ...profile, ...this.user.usage[profile.id] }));
    return [...policy, ...this.user.profiles.filter((profile) => !policyIds.has(profile.id))];
  }

  get(id: string): SiteProfile | undefined {
    return this.list().find((profile) => profile.id === id);
  }

  /** The most recently used profile. */
  lastUsed(): SiteProfile | undefined {
    return [...this.list()].sort((a, b) => (b.lastUsedAt ?? '').localeCompare(a.lastUsedAt ?? ''))[0];
  }

  add(input: NewSiteProfile): SiteProfile {
    const profile = siteProfileSchema.parse({ ...input, id: this.options.newId() });
    this.user = { ...this.user, profiles: [...this.user.profiles, profile] };
    this.save();
    return profile;
  }

  update(id: string, patch: Partial<NewSiteProfile>): SiteProfile {
    this.assertWritable(id);
    const current = this.user.profiles.find((profile) => profile.id === id);
    if (current === undefined) {
      throw new Error(`unknown profile ${id}`);
    }
    const next = siteProfileSchema.parse({ ...current, ...patch, id });
    this.user = { ...this.user, profiles: this.user.profiles.map((profile) => (profile.id === id ? next : profile)) };
    this.save();
    return next;
  }

  remove(id: string): void {
    this.assertWritable(id);
    this.user = { ...this.user, profiles: this.user.profiles.filter((profile) => profile.id !== id) };
    this.save();
  }

  /** Records a connection (and the login used, for convenience); allowed on policy profiles too. */
  touch(id: string, lastLogin?: string): void {
    const lastUsedAt = (this.options.now?.() ?? new Date()).toISOString();
    const usage = { lastUsedAt, ...(lastLogin === undefined ? {} : { lastLogin }) };
    if (this.policy.some((profile) => profile.id === id)) {
      this.user = { ...this.user, usage: { ...this.user.usage, [id]: { ...this.user.usage[id], ...usage } } };
    } else {
      this.user = {
        ...this.user,
        profiles: this.user.profiles.map((profile) => (profile.id === id ? { ...profile, ...usage } : profile)),
      };
    }
    this.save();
  }

  private assertWritable(id: string): void {
    if (this.policy.some((profile) => profile.id === id)) {
      throw new ReadOnlyProfileError(id);
    }
  }

  private readUser(): UserFile {
    const raw = this.options.files.read(this.options.userFile);
    if (raw === undefined) {
      return { version: 1, profiles: [], usage: {} };
    }
    const parsed = userFileSchema.safeParse(raw);
    if (!parsed.success) {
      this.options.warn?.(`ignoring invalid profile file ${this.options.userFile}`);
      return { version: 1, profiles: [], usage: {} };
    }
    return parsed.data;
  }

  private readPolicy(): SiteProfile[] {
    const result: SiteProfile[] = [];
    for (const file of this.options.policyFiles) {
      const raw = this.options.files.read(file);
      if (raw === undefined) {
        continue;
      }
      const parsed = policyFileSchema.safeParse(raw);
      if (!parsed.success) {
        this.options.warn?.(`ignoring invalid policy file ${file}`);
        continue;
      }
      for (const entry of parsed.data.profiles) {
        // Without an id, a stable one is derived from the first URL so usage survives restarts.
        const id = entry.id ?? stableId(entry.urls[0] ?? entry.name);
        if (!result.some((profile) => profile.id === id)) {
          result.push({ ...entry, id, readOnly: true });
        }
      }
    }
    return result;
  }

  private save(): void {
    this.options.files.write(this.options.userFile, this.user);
  }
}

/** A deterministic UUID-shaped id (FNV-1a based; uniqueness only, not security). */
function stableId(seed: string): string {
  const hex: string[] = [];
  let hash = 0x811c9dc5;
  for (let round = 0; round < 4; round++) {
    for (const char of `${round}:${seed}`) {
      hash ^= char.codePointAt(0) ?? 0;
      hash = Math.imul(hash, 0x01000193) >>> 0;
    }
    hex.push(hash.toString(16).padStart(8, '0'));
  }
  const s = hex.join('');
  return `${s.slice(0, 8)}-${s.slice(8, 12)}-4${s.slice(13, 16)}-8${s.slice(17, 20)}-${s.slice(20, 32)}`;
}
