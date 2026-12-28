import { describe, expect, it, vi } from 'vitest';
import { moveBy } from './commands.ts';
import type { Target } from './planStore.ts';
import { createSession } from './session.ts';

const plan = (x: number) => ({
  schemaVersion: 1,
  id: 'p1',
  kind: 'plan',
  name: { en: 'Plan' },
  canvas: { width: 100, height: 100 },
  layers: [{ id: 'l', name: {} }],
  elements: [{ id: 'e', type: 'text', layer: 'l', x, y: 0 }],
});
const target = (draftId: string, version = 1): Target => ({ draftId, version, operation: 'update', baseVersion: 3 });

function open(stored: { kind: 'stored' } | { kind: 'conflict'; theirs: unknown } = { kind: 'stored' }) {
  const write = vi.fn((on: Target) => Promise.resolve({ stored, target: { ...on, version: on.version + 1 } }));
  const session = createSession(write);
  session.read({ content: plan(0), target: target('d1') });
  session.pause(false);
  return { session, write, x: () => session.state().model?.document.elements[0]?.x };
}

describe('a plan from opening to closing', () => {
  it('SYN-U-245 does nothing to a plan that can only be looked at, but selects on it', () => {
    const { session, x } = open();
    session.pause(true);
    session.act('move', moveBy(['e'], 5, 0));
    session.select(['e']);
    expect(x()).toBe(0);
    expect(session.state().model?.selection).toEqual(['e']);
  });

  it('SYN-U-246 keeps unsaved work when only what the reader may see is given, and writes it to the next draft', async () => {
    const { session, write, x } = open();
    session.act('move', moveBy(['e'], 5, 0));
    session.pause(true);
    // The draft is gone; the published plan is read, without what this person may not see.
    session.read({ content: { ...plan(0), elements: [] }, target: undefined });
    expect(x()).toBe(5);
    session.read({ content: plan(0), target: target('d2', 7) });
    session.pause(false);
    expect(await session.save()).toBe(true);
    expect(write).toHaveBeenCalledOnce();
    expect(write.mock.calls[0]?.[0]).toMatchObject({ draftId: 'd2', version: 7 });
  });

  it('SYN-U-247 shows a newer version when nothing is unsaved, and a conflict when something is', () => {
    const { session, x } = open();
    session.read({ content: plan(40), target: target('d1', 2) });
    expect(x()).toBe(40);
    session.act('move', moveBy(['e'], 5, 0));
    session.read({ content: plan(90), target: target('d1', 3) });
    expect(x()).toBe(45);
    expect(session.state().status.kind).toBe('conflict');
    session.takeTheirs();
    expect(x()).toBe(90);
    expect(session.state().status.kind).toBe('saved');
  });

  it('SYN-U-248 says that a plan of a newer version cannot be opened', () => {
    const session = createSession(vi.fn());
    session.read({ content: { ...plan(0), schemaVersion: 99 }, target: target('d1') });
    expect(session.state()).toMatchObject({ model: undefined, unreadable: true });
  });
});
