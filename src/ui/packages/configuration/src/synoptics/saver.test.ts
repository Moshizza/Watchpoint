import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { openDocument, type PlanDocument } from './document.ts';
import { createSaver, retryAfterMs, saveAfterMs, type SaveStatus, type Stored } from './saver.ts';

const documentOf = (x: number) =>
  openDocument({
    schemaVersion: 1,
    id: 'p1',
    kind: 'plan',
    name: { en: 'Plan' },
    canvas: { width: 100, height: 100 },
    layers: [{ id: 'l', name: {} }],
    elements: [{ id: 'e', type: 'text', layer: 'l', x }],
  }) as PlanDocument;

function setup() {
  let document = documentOf(0);
  const answers: {
    document: PlanDocument;
    known: readonly unknown[];
    done(r: Stored): void;
    fail(e: unknown): void;
  }[] = [];
  const said: SaveStatus['kind'][] = [];
  const saver = createSaver(
    {
      current: () => document,
      store: (sent, known) =>
        new Promise((done, fail) => {
          answers.push({ document: sent, known, done, fail });
        }),
      onStatus: (status) => said.push(status.kind),
    },
    structuredClone(document),
  );
  return {
    saver,
    said,
    answers,
    change(x: number) {
      document = documentOf(x);
      saver.changed();
    },
    async answer(result: Stored | Error = { kind: 'stored' }) {
      const last = answers.at(-1);
      if (result instanceof Error) {
        last?.fail(result);
      } else {
        last?.done(result);
      }
      await vi.advanceTimersByTimeAsync(0);
    },
  };
}

beforeEach(() => {
  vi.useFakeTimers();
});
afterEach(() => {
  vi.useRealTimers();
});

describe('automatic saving', () => {
  it('SYN-U-069 A change is saved ten seconds after the first one, however long the work goes on', async () => {
    const { change, answers, answer, said } = setup();
    change(1);
    await vi.advanceTimersByTimeAsync(saveAfterMs - 1_000);
    change(2);
    expect(answers).toHaveLength(0);
    await vi.advanceTimersByTimeAsync(1_000);
    expect(answers.map((a) => a.document.elements[0]?.x)).toEqual([2]);
    await answer();
    expect(said).toEqual(['unsaved', 'saving', 'saved']);
    await vi.advanceTimersByTimeAsync(saveAfterMs * 3);
    expect(answers).toHaveLength(1);
  });

  it('SYN-U-212 A document changed back to what is saved is not written', async () => {
    const { change, answers, said } = setup();
    change(1);
    change(0);
    await vi.advanceTimersByTimeAsync(saveAfterMs * 2);
    expect(answers).toHaveLength(0);
    expect(said).toEqual(['unsaved', 'saved']);
  });

  it('SYN-U-213 What is changed during a write is not called saved, and is written after the usual time', async () => {
    const { change, answers, answer, said, saver } = setup();
    change(1);
    await vi.advanceTimersByTimeAsync(saveAfterMs);
    change(2);
    await answer();
    expect(said.at(-1)).toBe('unsaved');
    expect(answers).toHaveLength(1);
    await vi.advanceTimersByTimeAsync(saveAfterMs);
    expect(answers.at(-1)?.document.elements[0]?.x).toBe(2);
    await answer();
    expect(saver.status().kind).toBe('saved');
  });

  it('SYN-U-214 A write that fails is said and tried again until it succeeds; nothing is lost', async () => {
    const { change, answers, answer, said, saver } = setup();
    change(1);
    await vi.advanceTimersByTimeAsync(saveAfterMs);
    for (const delay of [...retryAfterMs, retryAfterMs.at(-1) ?? 0]) {
      const tries = answers.length;
      await answer(new Error('no network'));
      expect(said.at(-1)).toBe('failed');
      await vi.advanceTimersByTimeAsync(delay - 1);
      expect(answers).toHaveLength(tries);
      await vi.advanceTimersByTimeAsync(1);
      expect(answers).toHaveLength(tries + 1);
    }
    await answer();
    expect(saver.status().kind).toBe('saved');
  });

  it('SYN-U-215 After a write without an answer the server may hold it: it is known as ours, and written over', async () => {
    const { change, answers, answer, saver } = setup();
    change(1);
    await vi.advanceTimersByTimeAsync(saveAfterMs);
    await answer(new Error('timeout'));
    change(0);
    expect(saver.read(structuredClone(documentOf(1)))).toBe('same');
    await vi.advanceTimersByTimeAsync(retryAfterMs[0]);
    // Changed back to what was saved before, but the server may hold the other one.
    expect(answers.at(-1)?.document.elements[0]?.x).toBe(0);
    expect(answers.at(-1)?.known).toEqual([documentOf(0), documentOf(1)]);
  });

  it('SYN-U-216 Work of somebody else is never written over: saving stops until the person decides', async () => {
    const { change, answers, answer, said, saver } = setup();
    change(1);
    await vi.advanceTimersByTimeAsync(saveAfterMs);
    await answer({ kind: 'conflict', theirs: documentOf(9) });
    expect(saver.status()).toEqual({ kind: 'conflict', theirs: documentOf(9) });
    change(2);
    await vi.advanceTimersByTimeAsync(saveAfterMs * 10);
    expect(await saver.save()).toBe(false);
    expect(answers).toHaveLength(1);
    saver.reset(documentOf(2));
    expect(said.at(-1)).toBe('saved');
  });

  it('SYN-U-217 A plan read again is shown when nothing is unsaved, and a conflict when something is', () => {
    const { change, saver } = setup();
    expect(saver.read(documentOf(0))).toBe('same');
    expect(saver.read(documentOf(9))).toBe('newer');
    change(1);
    expect(saver.read(documentOf(0))).toBe('same');
    expect(saver.read(documentOf(9))).toBe('conflict');
  });

  it('SYN-U-218 While paused nothing is written; afterwards what waited is', async () => {
    const { change, answers, saver, answer } = setup();
    change(1);
    saver.pause(true);
    await vi.advanceTimersByTimeAsync(saveAfterMs * 2);
    change(2);
    expect(await saver.save()).toBe(false);
    expect(answers).toHaveLength(0);
    saver.pause(false);
    await vi.advanceTimersByTimeAsync(0);
    expect(answers.map((a) => a.document.elements[0]?.x)).toEqual([2]);
    await answer();
    expect(saver.status().kind).toBe('saved');
  });

  it('SYN-U-219 Saving at once also writes what is changed meanwhile, one write at a time', async () => {
    const { change, answers, answer, saver } = setup();
    change(1);
    const done = saver.save();
    const again = saver.save();
    expect(answers).toHaveLength(1);
    change(2);
    await answer();
    expect(answers).toHaveLength(2);
    await answer();
    expect(await Promise.all([done, again])).toEqual([true, true]);
    expect(answers).toHaveLength(2);
  });

  it('SYN-U-220 Closing the editor sends what is unsaved once more', () => {
    const { change, answers, saver, said } = setup();
    change(1);
    saver.close();
    expect(answers).toHaveLength(1);
    expect(said).toEqual(['unsaved']);
  });

  it('SYN-U-251 closing while a write is on its way also sends what was changed since', async () => {
    const { change, answers, answer, saver } = setup();
    change(1);
    await vi.advanceTimersByTimeAsync(saveAfterMs);
    change(2);
    saver.close();
    expect(answers).toHaveLength(1);
    await answer();
    expect(answers.map((a) => a.document.elements[0]?.x)).toEqual([1, 2]);
    await answer();
    await vi.advanceTimersByTimeAsync(saveAfterMs * 3);
    expect(answers).toHaveLength(2);
  });
});
