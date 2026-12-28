import { useState } from 'react';

type Doc = Record<string, unknown>;

interface Past {
  /** The document this history belongs to: another one that came from elsewhere begins a new history. */
  present: Doc;
  past: readonly Doc[];
  future: readonly Doc[];
  /** What the last change was about, and when: what is typed in one go is one step. */
  about: string | undefined;
  at: number;
}

const most = 200;
const oneGo = 1_000;

/** What a change is about, as a word; `undefined`: it adds or removes something, and stands for itself. */
function aboutOf(before: Doc, after: Doc): string | undefined {
  const keys = [...new Set([...Object.keys(before), ...Object.keys(after)])].filter(
    (key) => before[key] !== after[key],
  );
  const [key] = keys;
  if (key === undefined || keys.length > 1) {
    return undefined;
  }
  const [a, b] = [before[key], after[key]];
  if (!Array.isArray(a) || !Array.isArray(b)) {
    return key;
  }
  return a.length === b.length ? `${key}/${a.flatMap((x, at) => (x === b[at] ? [] : [at])).join()}` : undefined;
}

/** The same content; the server may give the members back in another order. */
export function same(a: unknown, b: unknown): boolean {
  if (a === b) {
    return true;
  }
  if (
    typeof a !== 'object' ||
    typeof b !== 'object' ||
    a === null ||
    b === null ||
    Array.isArray(a) !== Array.isArray(b)
  ) {
    return false;
  }
  const [x, y] = [a as Doc, b as Doc];
  const keys = Object.keys(x);
  return keys.length === Object.keys(y).length && keys.every((key) => key in y && same(x[key], y[key]));
}

/** Undo and redo of a document in a form. The documents share what is the same, so the steps cost little. */
export function useHistory(value: Doc, setValue: (next: Doc) => void) {
  const [stored, setHistory] = useState<Past>({ present: value, past: [], future: [], about: undefined, at: 0 });
  let history = stored;
  if (stored.present !== value) {
    // After a save the same document comes back as another object, and what was done before can still be undone.
    history = same(stored.present, value)
      ? { ...stored, present: value }
      : { present: value, past: [], future: [], about: undefined, at: 0 };
    setHistory(history);
  }
  const go = (next: Past) => {
    setHistory(next);
    setValue(next.present);
  };
  return {
    change: (next: Doc) => {
      if (next === value) {
        return;
      }
      const about = aboutOf(value, next);
      const at = Date.now();
      const joined = about !== undefined && about === history.about && at - history.at < oneGo;
      go({
        present: next,
        past: joined ? history.past : [...history.past, value].slice(-most),
        future: [],
        about,
        at,
      });
    },
    undo:
      history.past.length === 0
        ? undefined
        : () => {
            go({
              present: history.past.at(-1) as Doc,
              past: history.past.slice(0, -1),
              future: [value, ...history.future],
              about: undefined,
              at: 0,
            });
          },
    redo:
      history.future.length === 0
        ? undefined
        : () => {
            go({
              present: history.future[0] as Doc,
              past: [...history.past, value],
              future: history.future.slice(1),
              about: undefined,
              at: 0,
            });
          },
  };
}
