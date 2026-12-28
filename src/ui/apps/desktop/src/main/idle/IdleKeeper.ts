import { z } from 'zod';
import type { IdleState } from '../../shared/bridge.ts';
import type { JsonFiles } from '../system/files.ts';

const stateSchema = z.object({ last: z.number(), locked: z.boolean() });
const fileSchema = z.object({ version: z.literal(1), entries: z.record(z.string(), stateSchema) });
/** An input is written to the file this often only; after a crash the client counts from a little earlier. */
const writeMs = 10_000;

/**
 * Since when nobody touched the windows of a person, and whether they are locked (spec DSK §9, UIO §4.2), per profile and user: one
 * state for all windows, whichever node they come from. It is in `userData/idle.json`, so that a locked client starts locked. Nothing
 * in it is secret.
 */
export class IdleKeeper {
  private readonly entries: Map<string, IdleState>;
  private written = 0;
  private readonly options: {
    files: JsonFiles;
    file: string;
    /** Tells every window. */
    changed(userKey: string, state: IdleState): void;
  };

  constructor(options: IdleKeeper['options']) {
    this.options = options;
    const parsed = fileSchema.safeParse(options.files.read(options.file));
    this.entries = new Map(parsed.success ? Object.entries(parsed.data.entries) : []);
  }

  load(profileId: string, userKey: string): IdleState | undefined {
    return this.entries.get(entryKey(profileId, userKey));
  }

  /** Somebody typed or clicked; no effect while locked. */
  input(profileId: string, userKey: string, at: number): void {
    if (this.load(profileId, userKey)?.locked === false) {
      this.set(profileId, userKey, { last: at, locked: false }, Math.abs(at - this.written) >= writeMs);
    }
  }

  /** Locks, unless another window had an input later than `last`; answers what holds now. */
  lock(profileId: string, userKey: string, last: number): IdleState {
    const now = this.load(profileId, userKey);
    if (now !== undefined && !now.locked && now.last > last) {
      return now;
    }
    return this.set(profileId, userKey, { last, locked: true }, true);
  }

  open(profileId: string, userKey: string, at: number): void {
    this.set(profileId, userKey, { last: at, locked: false }, true);
  }

  removeProfile(profileId: string): void {
    for (const key of [...this.entries.keys()].filter((k) => k.startsWith(`${profileId}\n`))) {
      this.entries.delete(key);
    }
    this.save();
  }

  private set(profileId: string, userKey: string, state: IdleState, write: boolean): IdleState {
    this.entries.set(entryKey(profileId, userKey), state);
    if (write) {
      this.written = state.last;
      this.save();
    }
    this.options.changed(userKey, state);
    return state;
  }

  private save(): void {
    this.options.files.write(this.options.file, { version: 1, entries: Object.fromEntries(this.entries) });
  }
}

function entryKey(profileId: string, userKey: string): string {
  return `${profileId}\n${userKey}`;
}
