import { ApiError } from '@watchpoint/api-client';
import { describe, expect, it, vi } from 'vitest';
import type { ConfigApi } from '../shared/configApi.ts';
import { openDocument, type PlanDocument } from './document.ts';
import { planType, readPlanIn, writePlan } from './planStore.ts';

const ref = { type: planType, id: 'p1' };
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

/** A draft with one plan; a write needs the version of the draft. */
function setup() {
  const held = { version: 4, content: documentOf(0) as unknown };
  const sent: number[] = [];
  const conflict = new ApiError({ status: 412, code: 'common.version.conflict' } as never);
  Object.assign(conflict, { status: 412, code: 'common.version.conflict' });
  const api = {
    getDraft: () => Promise.resolve({ id: 'd1', version: held.version, entries: [] }),
    getObject: () => Promise.resolve({ source: 'live', liveVersion: 7, document: { content: held.content } }),
    setEntry: (draft: { version: number }, body: { content: unknown }) => {
      sent.push(draft.version);
      if (draft.version !== held.version) {
        return Promise.reject(conflict);
      }
      held.version += 1;
      held.content = body.content;
      return Promise.resolve({ draft: { id: 'd1', version: held.version }, problems: [] });
    },
  } as unknown as ConfigApi;
  return { api, held, sent };
}

describe('writing a plan into its draft', () => {
  it('SYN-U-221 is based on the version the plan was read with; another change of the draft is no obstacle', async () => {
    const { api, held, sent } = setup();
    const { target } = await readPlanIn(api, 'd1', ref);
    expect(target).toMatchObject({ version: 4, baseVersion: 7, operation: 'update' });
    // Somebody saves a door into the same draft.
    held.version = 9;
    const onDraft = vi.fn();
    const result = await writePlan(api, ref, target as never, documentOf(1), [documentOf(0)], onDraft);
    expect(result.stored).toEqual({ kind: 'stored' });
    expect(result.target.version).toBe(10);
    expect(sent).toEqual([4, 9]);
    expect(onDraft).toHaveBeenCalledOnce();
  });

  it('SYN-U-222 writes nothing when somebody else changed the plan, and gives back what they made', async () => {
    const { api, held } = setup();
    const { target } = await readPlanIn(api, 'd1', ref);
    held.version = 5;
    held.content = documentOf(9);
    const result = await writePlan(api, ref, target as never, documentOf(1), [documentOf(0)], vi.fn());
    expect(result.stored).toEqual({ kind: 'conflict', theirs: documentOf(9) });
    expect(held).toEqual({ version: 5, content: documentOf(9) });
  });

  it('SYN-U-223 knows its own work after a write whose answer was lost', async () => {
    const { api, held } = setup();
    const { target } = await readPlanIn(api, 'd1', ref);
    held.version = 5;
    held.content = documentOf(1);
    const result = await writePlan(api, ref, target as never, documentOf(2), [documentOf(0), documentOf(1)], vi.fn());
    expect(result.stored).toEqual({ kind: 'stored' });
    expect(held.content).toEqual(documentOf(2));
  });
});
