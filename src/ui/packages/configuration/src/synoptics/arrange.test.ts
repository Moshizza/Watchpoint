import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import type { Box } from '@watchpoint/operation/synoptics';
import { describe, expect, it } from 'vitest';
import { planContent } from '../test-support/plans.tsx';
import { align, distribute, group, lostWith, reorder, setLocked, ungroup } from './arrange.ts';
import { clipboardOf, copyOf, pasteOf } from './clipboard.ts';
import { openDocument, type PlanDocument } from './document.ts';
import { boxesOf } from './picking.ts';

const rect = (x: number, y: number, w = 10, h = 10, more: object = {}) => ({
  type: 'shape',
  shape: 'rect',
  x,
  y,
  w,
  h,
  ...more,
});
const documentOf = (elements: object[], more: object = {}): PlanDocument => {
  const document = openDocument({ ...planContent('p1', elements), ...more });
  if (document === undefined) {
    throw new Error('not a plan');
  }
  return document;
};
const of = (document: PlanDocument, id: string) => document.elements.find((e) => e.id === id);
const ids = (document: PlanDocument) => document.elements.map((e) => e.id);
const places = (document: PlanDocument) => document.elements.map((e) => [e.x, e.y]);
/** What is seen: the box of each element on the plan, to a tenth. */
const seen = (document: PlanDocument): Record<string, number[]> =>
  Object.fromEntries(
    [...boxesOf(document)].map(([id, b]: [string, Box]) => [
      id,
      [b.left, b.top, b.right, b.bottom].map((v) => Math.round(v * 10) / 10),
    ]),
  );
const twoLayers = {
  layers: [
    { id: 'l', name: {} },
    { id: 'k', name: {} },
  ],
};

describe('aligning and distributing', () => {
  it('SYN-U-063 aligns to the side or middle of everything selected, by what is seen', () => {
    const document = documentOf([rect(0, 0, 10), rect(30, 40, 20), rect(100, 90, 10), rect(500, 500)]);
    const x = (side: Parameters<typeof align>[1]) =>
      align(['e0', 'e1', 'e2'], side, boxesOf(document))(document).elements.map((e) => e.x);
    expect(x('left')).toEqual([0, 0, 0, 500]);
    expect(x('right')).toEqual([100, 90, 100, 500]);
    expect(x('centre')).toEqual([50, 45, 50, 500]);
    const middle = align(['e0', 'e1', 'e2'], 'middle', boxesOf(document))(document);
    expect(middle.elements.map((e) => e.y)).toEqual([45, 45, 45, 500]);
    // Turned by 90 degrees around its corner it reaches from -10 to 0.
    const turned = documentOf([rect(0, 0, 10, 10, { rotation: 90 }), rect(50, 0)]);
    expect(seen(align(['e0', 'e1'], 'left', boxesOf(turned))(turned))).toMatchObject({
      e0: [-10, 0, 0, 10],
      e1: [-10, 0, 0, 10],
    });
  });

  it('SYN-U-253 a locked element gives the line to align to, and does not move itself', () => {
    const document = documentOf([rect(0, 0, 10, 10, { locked: true }), rect(30, 40)]);
    expect(places(align(['e0', 'e1'], 'left', boxesOf(document))(document))).toEqual([
      [0, 0],
      [0, 40],
    ]);
    expect(align(['e0'], 'left', boxesOf(document))(document)).toBe(document);
  });

  it('SYN-U-254 distributes with equal gaps between the outermost two, whatever the order they were chosen in', () => {
    const document = documentOf([rect(100, 0, 20), rect(0, 5, 10), rect(12, 9, 30)]);
    const spread = distribute(['e0', 'e1', 'e2'], 'across', boxesOf(document))(document);
    // 120 wide, 60 of it elements: two gaps of 30.
    expect(places(spread)).toEqual([
      [100, 0],
      [0, 5],
      [40, 9],
    ]);
    expect(distribute(['e0', 'e1'], 'across', boxesOf(document))(document)).toBe(document);
  });
});

describe('the drawing order', () => {
  const document = () => documentOf([rect(0, 0), rect(1, 0), rect(2, 0, 9, 9, { layer: 'k' }), rect(3, 0)], twoLayers);

  it('SYN-U-064 brings to the front, one step up or down, and to the back, within its layer', () => {
    expect(ids(reorder(['e0'], 'front')(document()))).toEqual(['e1', 'e3', 'e2', 'e0']);
    expect(ids(reorder(['e0'], 'forward')(document()))).toEqual(['e1', 'e0', 'e2', 'e3']);
    expect(ids(reorder(['e3'], 'backward')(document()))).toEqual(['e0', 'e3', 'e2', 'e1']);
    expect(ids(reorder(['e3'], 'back')(document()))).toEqual(['e3', 'e0', 'e2', 'e1']);
  });

  it('SYN-U-255 several keep their order among themselves, and nothing changes at the end', () => {
    const start = documentOf([rect(0, 0), rect(1, 0), rect(2, 0), rect(3, 0)]);
    expect(ids(reorder(['e1', 'e0'], 'forward')(start))).toEqual(['e2', 'e0', 'e1', 'e3']);
    expect(ids(reorder(['e2', 'e0'], 'front')(start))).toEqual(['e1', 'e3', 'e0', 'e2']);
    expect(reorder(['e2', 'e3'], 'forward')(start)).toBe(start);
    expect(reorder(['e0'], 'back')(start)).toBe(start);
  });
});

describe('groups and locks', () => {
  it('SYN-U-065 a group looks as before, holds its elements in their order, and stands where the uppermost was', () => {
    const start = documentOf([rect(10, 20), rect(0, 0), rect(50, 60), rect(90, 90)]);
    const grouped = group(['e2', 'e0'], 'g', boxesOf(start))(start);
    expect(ids(grouped)).toEqual(['e0', 'e1', 'e2', 'g', 'e3']);
    expect(of(grouped, 'g')).toEqual({ id: 'g', type: 'group', layer: 'l', x: 10, y: 20, children: ['e0', 'e2'] });
    expect(seen(grouped)).toEqual({ g: [10, 20, 60, 70], e1: [0, 0, 10, 10], e3: [90, 90, 100, 100] });
    expect(group(['e0'], 'g', boxesOf(start))(start)).toBe(start);
  });

  it('SYN-U-256 a group puts what is in it on one layer, the one of the uppermost element', () => {
    const start = documentOf([rect(0, 0), rect(5, 5, 9, 9, { layer: 'k' })], twoLayers);
    const grouped = group(['e0', 'e1'], 'g', boxesOf(start))(start);
    expect(grouped.elements.map((e) => [e.id, e.layer])).toEqual([
      ['e0', 'k'],
      ['e1', 'k'],
      ['g', 'k'],
    ]);
  });

  it('SYN-U-257 taking a turned and enlarged group apart changes nothing that is seen', () => {
    const start = documentOf([
      rect(10, 0, 20, 10, { rotation: 15 }),
      { type: 'group', x: 100, y: 50, rotation: 30, scale: 2, minZoom: 0.5, children: ['e0', 'e2'] },
      rect(40, 40),
    ]);
    const apart = ungroup(['e1'])(start);
    expect(ids(apart)).toEqual(['e0', 'e2']);
    const [first] = apart.elements;
    expect(first).toMatchObject({ rotation: 45, scale: 2, minZoom: 0.5 });
    const boxes = Object.values(seen(apart));
    const all = [0, 1].map((i) => Math.min(...boxes.map((b) => b[i] ?? 0)));
    expect(all).toEqual(seen(start)['e1']?.slice(0, 2));
    expect(ungroup(['e0'])(apart)).toBe(apart);
  });

  it('SYN-U-273 what a group gives to its elements is allowed for every type of element', () => {
    const { $defs } = JSON.parse(
      readFileSync(join(import.meta.dirname, '../../../../../../schemas/synoptic.schema.json'), 'utf8'),
    ) as {
      $defs: Record<string, { properties: Record<string, unknown> }>;
    };
    const types = Object.keys($defs).filter((name) => name.startsWith('element-'));
    const start = documentOf([
      rect(1, 1, 5, 5, { minZoom: 0.1, scale: 90_000 }),
      { type: 'group', x: 9, y: 9, rotation: 30, scale: 2, minZoom: 0.5, maxZoom: 4, children: ['e0'] },
    ]);
    const [part] = ungroup(['e1'])(start).elements;
    const before = new Map(Object.entries(start.elements[0] ?? {}));
    const given = Object.entries(part ?? {}).flatMap(([key, value]) => (value === before.get(key) ? [] : [key]));
    expect(given.sort()).toEqual(['maxZoom', 'minZoom', 'rotation', 'scale', 'x', 'y']);
    expect(types.length).toBeGreaterThan(10);
    const refused = types.flatMap((type) => given.filter((key) => !(key in ($defs[type]?.properties ?? {}))));
    expect(refused).toEqual([]);
    // The largest scale a document may hold.
    expect(($defs['element-shape']?.properties['scale'] as { maximum: number }).maximum).toBe(100_000);
    expect(part?.scale).toBe(100_000);
  });

  it('SYN-U-274 knows what goes with a group and cannot be given to its elements', () => {
    const start = documentOf([
      rect(0, 0),
      { type: 'group', children: ['e0'] },
      rect(9, 9),
      { type: 'group', children: ['e2'], visibleWhen: { expression: 'site.armed' } },
      rect(20, 20),
      { type: 'group', children: ['e4'], label: { en: 'Pumps' }, locked: true },
    ]);
    expect(lostWith(start, ['e0', 'e1'])).toBe(false);
    expect(lostWith(start, ['e1', 'e3'])).toBe(true);
    // A locked group is not taken apart.
    expect(lostWith(start, ['e5'])).toBe(false);
    expect(lostWith(setLocked(['e5'], false)(start), ['e5'])).toBe(true);
  });

  it('SYN-U-258 a locked element can be unlocked, and on a locked layer neither', () => {
    const start = documentOf([rect(0, 0), rect(1, 1, 9, 9, { layer: 'k' })], {
      layers: [
        { id: 'l', name: {} },
        { id: 'k', name: {}, locked: true },
      ],
    });
    const locked = setLocked(['e0', 'e1'], true)(start);
    expect(locked.elements.map((e) => e.locked)).toEqual([true, undefined]);
    expect(setLocked(['e0'], true)(locked)).toBe(locked);
    // As if it had never been locked.
    expect(setLocked(['e0'], false)(locked)).toEqual(start);
  });
});

describe('copy and paste', () => {
  let next = 0;
  const newId = () => `n${String((next += 1))}`;

  it('SYN-U-066 pastes into another plan with new ids, and every binding and unknown field as it was', () => {
    next = 0;
    const from = documentOf([
      { type: 'device', device: 'd1', x: 5, y: 5, later: { kept: true } },
      { type: 'group', x: 100, y: 0, children: ['e0'] },
      rect(0, 0),
    ]);
    const copied = copyOf(from, ['e1'], boxesOf(from));
    const to = documentOf([rect(7, 7)], { id: 'p2', layers: [{ id: 'other', name: {} }], elements: [] });
    const { command, ids: pasted } = pasteOf(copied, to, { newId });
    const after = command(to);
    expect(after.elements).toEqual([
      { id: 'n1', type: 'device', layer: 'other', device: 'd1', x: 5, y: 5, later: { kept: true } },
      { id: 'n2', type: 'group', layer: 'other', x: 100, y: 0, children: ['n1'] },
    ]);
    expect(pasted).toEqual(['n2']);
    // The original is not touched.
    expect(ids(from)).toEqual(['e0', 'e1', 'e2']);
  });

  it('SYN-U-067 a duplicate stands beside its original, on its layer', () => {
    next = 0;
    const start = documentOf([rect(0, 0, 9, 9, { layer: 'k' }), rect(50, 50)], twoLayers);
    const { command, ids: made } = pasteOf(copyOf(start, ['e0'], boxesOf(start)), start, { newId, beside: 1 });
    const after = command(start);
    expect(after.elements[2]).toEqual({ ...start.elements[0], id: 'n1', x: 20, y: 20 });
    expect(made).toEqual(['n1']);
  });

  it('SYN-U-259 what would lie outside the other plan is put into its middle', () => {
    const from = documentOf([rect(900, 700, 40, 40)]);
    const to = documentOf([], { canvas: { width: 200, height: 100 } });
    const { command } = pasteOf(copyOf(from, ['e0'], boxesOf(from)), to, { newId });
    expect(places(command(to))).toEqual([[80, 30]]);
  });

  it('SYN-U-260 a smart symbol brings its definition, and a plan without a free layer takes nothing', () => {
    const symbol = { id: 's1', name: {}, parameters: [], elements: [{ type: 'icon', icon: 'x' }] };
    const from = documentOf([{ type: 'smartSymbolInstance', definition: 's1', x: 0, y: 0 }], {
      smartSymbols: [symbol],
    });
    const copied = copyOf(from, ['e0'], boxesOf(from));
    const to = documentOf([]);
    expect(pasteOf(copied, to, { newId }).command(to)['smartSymbols']).toEqual([symbol]);
    // Where it is known already it is not doubled.
    expect(pasteOf(copied, from, { newId }).command(from)['smartSymbols']).toBe(from['smartSymbols']);
    const locked = documentOf([], { layers: [{ id: 'l', name: {}, locked: true }] });
    expect(pasteOf(copied, locked, { newId }).command(locked)).toBe(locked);
  });

  it('SYN-U-264 what one person copied is not given to the next one who signs in', () => {
    const window = {};
    const start = documentOf([rect(0, 0)]);
    clipboardOf(window, 'one').put(copyOf(start, ['e0'], boxesOf(start)));
    expect(clipboardOf(window, 'two').has()).toBe(false);
    expect(clipboardOf(window, 'two').take(start)).toBeUndefined();
    // Pasted again it lies a little further each time.
    expect(clipboardOf(window, 'one').take(start)?.beside).toBe(1);
    expect(clipboardOf(window, 'one').take(start)?.beside).toBe(2);
    expect(clipboardOf(window, 'one').take({ ...start, id: 'p2' })?.beside).toBe(0);
  });
});
