import { useT } from '@watchpoint/i18n';
import { useCallback } from 'react';
import type { PatchOperation } from './configApi.ts';

/** Translates a problem or fix code with its arguments (`errors.<code>`, spec UIC §8); unknown codes show as is. */
export function useCodeText(): (code: string, args?: Readonly<Record<string, unknown>>) => string {
  const t = useT('errors');
  return useCallback(
    (code, args = {}) => {
      const text = t(code, { ...args });
      return text.startsWith('⟦') ? code : text;
    },
    [t],
  );
}

/** Segments of a JSON pointer (RFC 6901). */
export function pointerSegments(pointer: string): string[] {
  if (pointer === '' || pointer === '/') {
    return [];
  }
  return pointer
    .replace(/^\//, '')
    .split('/')
    .map((segment) => segment.replace(/~1/g, '/').replace(/~0/g, '~'));
}

/** The value at a JSON pointer, or undefined. */
export function valueAt(document: unknown, pointer: string): unknown {
  let current: unknown = document;
  for (const segment of pointerSegments(pointer)) {
    if (typeof current !== 'object' || current === null) {
      return undefined;
    }
    current = (current as Record<string, unknown>)[segment];
  }
  return current;
}

const clone = <T>(value: T): T => (value === undefined ? value : (JSON.parse(JSON.stringify(value)) as T));

/** A copy of `document` with `value` at `pointer` (undefined removes it); missing objects on the way are created. */
export function withValueAt(document: unknown, pointer: string, value: unknown): unknown {
  const segments = pointerSegments(pointer);
  if (segments.length === 0) {
    return clone(value);
  }
  const root = (typeof document === 'object' && document !== null ? clone(document) : {}) as Record<string, unknown>;
  let current = root;
  segments.slice(0, -1).forEach((segment) => {
    const next = current[segment];
    if (typeof next !== 'object' || next === null) {
      current[segment] = {};
    }
    current = current[segment] as Record<string, unknown>;
  });
  const last = segments.at(-1) ?? '';
  if (Array.isArray(current)) {
    const index = last === '-' ? current.length : Number(last);
    if (value === undefined) {
      current.splice(index, 1);
    } else {
      current[index] = clone(value);
    }
  } else if (value === undefined) {
    Reflect.deleteProperty(current, last);
  } else {
    current[last] = clone(value);
  }
  return root;
}

/** Applies a JSON Patch (`add`, `remove`, `replace`: the operations of CFG fix suggestions) to a copy of `document`. */
export function applyPatch(document: unknown, patch: readonly PatchOperation[]): unknown {
  return patch.reduce<unknown>(
    (current, operation) =>
      withValueAt(current, operation.path, operation.op === 'remove' ? undefined : operation.value),
    document,
  );
}

/**
 * Id of the form field showing a JSON pointer: its first segment (`/settings/host` → the settings form's `host`); a custom
 * field or a member of the geometry or coordinates has an input of its own.
 */
export function fieldIdOf(pointer: string | null | undefined): string | undefined {
  const segments = pointerSegments(pointer ?? '');
  if (['customFields', 'geometry', 'coordinates'].includes(segments[0] ?? '') && segments.length > 1) {
    return `field-${segments[0]}-${segments[1] ?? ''}`;
  }
  const key = segments[0] === 'settings' && segments.length > 1 ? segments[1] : segments[0];
  return key === undefined ? undefined : `field-${key}`;
}
