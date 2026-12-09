import { mkdirSync, readFileSync, renameSync, writeFileSync } from 'node:fs';
import { dirname } from 'node:path';

/** Small JSON and binary files of the shell (profiles, instance id, token vault). */
export interface JsonFiles {
  /** The parsed file, or undefined when it does not exist or is not valid JSON. */
  read(path: string): unknown;
  /** Writes atomically (temporary file then rename) with owner-only permissions. */
  write(path: string, value: unknown): void;
}

export const nodeJsonFiles: JsonFiles = {
  read(path) {
    let text: string;
    try {
      text = readFileSync(path, 'utf8');
    } catch {
      return undefined;
    }
    try {
      return JSON.parse(text) as unknown;
    } catch {
      return undefined;
    }
  },
  write(path, value) {
    mkdirSync(dirname(path), { recursive: true, mode: 0o700 });
    const temporary = `${path}.tmp`;
    writeFileSync(temporary, `${JSON.stringify(value, null, 2)}\n`, { mode: 0o600 });
    renameSync(temporary, path);
  },
};

/** In-memory files for tests. */
export function memoryJsonFiles(initial: Record<string, unknown> = {}): JsonFiles & { data: Map<string, string> } {
  const data = new Map(Object.entries(initial).map(([key, value]) => [key, JSON.stringify(value)]));
  return {
    data,
    read: (path) => {
      const text = data.get(path);
      if (text === undefined) {
        return undefined;
      }
      try {
        return JSON.parse(text) as unknown;
      } catch {
        return undefined;
      }
    },
    write: (path, value) => {
      data.set(path, JSON.stringify(value));
    },
  };
}
