import { drawList, readPlan, type DrawItem } from '@watchpoint/operation/synoptics';
import { describe, expect, it } from 'vitest';
import { moveBy, pull, remove, rotateBy, scaleBy, setPlan } from './commands.ts';
import { openDocument, rootIds, sameContent, type PlanDocument } from './document.ts';
import { redo, run, select, startModel, undo, type Command, type PlanModel } from './history.ts';

const words = { deleted: '', unavailable: '', broken: '' };

function documentOf(elements: object[], more: object = {}): PlanDocument {
  const document = openDocument({
    schemaVersion: 1,
    id: 'p1',
    kind: 'plan',
    name: { en: 'Plan' },
    canvas: { width: 1000, height: 800, unit: 'px' },
    layers: [{ id: 'l', name: { en: 'Layer' } }],
    elements: elements.map((e, i) => ({ id: `e${String(i)}`, layer: 'l', ...e })),
    ...more,
  });
  if (document === undefined) {
    throw new Error('not a plan');
  }
  return document;
}

function itemsOf(document: PlanDocument): ReadonlyMap<string, DrawItem> {
  const plan = readPlan(document);
  return new Map(plan === undefined ? [] : drawList(plan, { culture: 'en', words }).map((i) => [i.id, i]));
}

function itemOf(document: PlanDocument, id = 'e0'): DrawItem {
  const item = itemsOf(document).get(id);
  if (item === undefined) {
    throw new Error(`no item ${id}`);
  }
  return item;
}

const element = (document: PlanDocument, i = 0) => document.elements[i] as Record<string, unknown> | undefined;

describe('the document', () => {
  it('SYN-U-200 A document opened and not changed is the same document, with every field nobody knows', () => {
    const content = {
      schemaVersion: 1,
      id: 'p1',
      kind: 'plan',
      name: { en: 'Plan', xx: 'later' },
      canvas: { width: 10, height: 10, later: { deep: [1, null] } },
      layers: [{ id: 'l', name: {}, later: true }],
      elements: [{ id: 'e', type: 'hologram', layer: 'l', later: 1 }],
      later: 'kept',
    };
    const before = structuredClone(content);
    expect(openDocument(content)).toBe(content);
    const moved = moveBy(['e'], 1, 0)(content as unknown as PlanDocument);
    expect(content).toEqual(before);
    expect(moved).toEqual({ ...before, elements: [{ ...before.elements[0], x: 1, y: 0 }] });
  });

  it('SYN-U-201 What cannot be shown whole is not opened: a newer version, an element without an id', () => {
    const plan = documentOf([]);
    expect(openDocument({ ...plan, schemaVersion: 99 })).toBeUndefined();
    expect(openDocument({ ...plan, elements: [{ type: 'text', layer: 'l' }] })).toBeUndefined();
    expect(openDocument('no plan')).toBeUndefined();
  });

  it('SYN-U-202 Two documents are the same whatever the order of their members, and not with another list order', () => {
    expect(sameContent({ a: 1, b: { c: [1, 2] } }, { b: { c: [1, 2] }, a: 1 })).toBe(true);
    expect(sameContent({ a: [1, 2] }, { a: [2, 1] })).toBe(false);
    expect(sameContent({ a: 1 }, { a: 1, b: null })).toBe(false);
    expect(sameContent({ a: 1 }, { a: 1, b: undefined })).toBe(true);
    expect(sameContent([], {})).toBe(false);
  });
});

describe('commands', () => {
  it('SYN-U-203 A move changes the chosen elements only, and none that is locked or on a locked layer', () => {
    const document = documentOf(
      [
        { type: 'text', x: 1, y: 2 },
        { type: 'text', x: 1, y: 2, locked: true },
        { type: 'text', x: 1, y: 2, layer: 'k' },
        { type: 'text', x: 1, y: 2 },
      ],
      {
        layers: [
          { id: 'l', name: {} },
          { id: 'k', name: {}, locked: true },
        ],
      },
    );
    const moved = moveBy(['e0', 'e1', 'e2'], 10, -5)(document);
    expect(moved.elements.map((e) => [e.x, e.y])).toEqual([
      [11, -3],
      [1, 2],
      [1, 2],
      [1, 2],
    ]);
    expect(moved.elements[3]).toBe(document.elements[3]);
    expect(moveBy(['e1'], 10, 10)(document)).toBe(document);
  });

  it('SYN-U-204 A turn goes around the middle given and stays within a full circle', () => {
    const document = documentOf([{ type: 'shape', shape: 'rect', x: 10, y: 0, rotation: 300 }]);
    const turned = rotateBy(['e0'], 90, { x: 0, y: 0 })(document);
    expect(element(turned)).toMatchObject({ x: 0, y: 10, rotation: 30 });
    expect(element(rotateBy(['e0'], -300, { x: 10, y: 0 })(document))).toMatchObject({ x: 10, y: 0, rotation: 0 });
  });

  it.each([
    ['rect', { type: 'shape', shape: 'rect', x: 10, y: 20, w: 100, h: 50 }],
    ['turned rect', { type: 'shape', shape: 'rect', x: 10, y: 20, w: 100, h: 50, rotation: 30, scale: 2 }],
    [
      'zone',
      {
        type: 'zone',
        points: [
          [10, 10],
          [90, 10],
          [90, 60],
        ],
      },
    ],
    ['device', { type: 'device', device: 'd', x: 50, y: 50, size: 40, showLabel: false }],
    ['text', { type: 'text', x: 5, y: 5, w: 100, text: { en: 'Hall' } }],
  ])('SYN-U-205 A pull at the right or left side keeps the other side where it is (%s)', (_, given) => {
    const document = documentOf([given]);
    /** The middle of a side, on the plan. */
    const side = (of: PlanDocument, right: boolean) => {
      const item = itemOf(of);
      const { x, y, rotation, scale } = item.placement;
      const xs = item.shapes.flatMap((s) =>
        s.draw === 'line'
          ? s.points.map((p) => p[0])
          : s.draw === 'symbol'
            ? [-s.size / 2, s.size / 2]
            : 'x' in s
              ? [s.x, s.x + ('w' in s ? s.w : (s.width ?? 0))]
              : [],
      );
      const at = (right ? Math.max(...xs) : Math.min(...xs)) * scale;
      const turn = (rotation * Math.PI) / 180;
      return { x: x + at * Math.cos(turn), y: y + at * Math.sin(turn) };
    };
    const turn = (itemOf(document).placement.rotation * Math.PI) / 180;
    const pulled = pull(itemOf(document), { x: 1, y: 0 }, 20 * Math.cos(turn), 20 * Math.sin(turn))(document);
    expect(side(pulled, false).x).toBeCloseTo(side(document, false).x, 1);
    expect(side(pulled, true).x).toBeCloseTo(side(document, true).x + 20 * Math.cos(turn), 1);
    const left = pull(itemOf(document), { x: -1, y: 0 }, 20 * Math.cos(turn), 20 * Math.sin(turn))(document);
    expect(side(left, true).x).toBeCloseTo(side(document, true).x, 1);
    expect(side(left, false).x).toBeCloseTo(side(document, false).x + 20 * Math.cos(turn), 1);
  });

  it('SYN-U-206 A pull past the other side leaves a size, and a symbol stays as wide as high', () => {
    const rect = documentOf([{ type: 'shape', shape: 'rect', x: 0, y: 0, w: 100, h: 50 }]);
    expect(element(pull(itemOf(rect), { x: 1, y: 1 }, -500, -500)(rect))).toMatchObject({ x: 0, y: 0, w: 1, h: 1 });
    const device = documentOf([{ type: 'device', device: 'd', x: 50, y: 50 }]);
    const pulled = pull(itemOf(device), { x: 1, y: 1 }, 32, 0)(device);
    expect(element(pulled)).toMatchObject({ size: 64, x: 66, y: 66 });
    expect(element(pulled)).not.toHaveProperty('w');
  });

  it('SYN-U-207 Several elements grow as a picture: distances, sizes and texts', () => {
    const document = documentOf([
      { type: 'shape', shape: 'rect', x: 10, y: 10, w: 20, h: 20 },
      { type: 'text', x: 50, y: 10, w: 40, text: { en: 'A' }, fontSize: 10 },
      { type: 'group', x: 100, y: 0, children: ['e3'] },
      { type: 'icon', icon: 'x', x: 5, y: 5 },
    ]);
    const grown = scaleBy(itemsOf(document), ['e0', 'e1', 'e2'], 2, { x: 10, y: 10 })(document);
    expect(element(grown, 0)).toMatchObject({ x: 10, y: 10, w: 40, h: 40 });
    expect(element(grown, 1)).toMatchObject({ x: 90, y: 10, w: 80, fontSize: 20 });
    expect(element(grown, 2)).toMatchObject({ x: 190, y: -10, scale: 2 });
    expect(element(grown, 3)).toBe(element(document, 3));
  });

  it('SYN-U-208 Taking a group out takes its children; a group that loses its last child goes', () => {
    const document = documentOf([
      { type: 'group', children: ['e1', 'e2'] },
      { type: 'text' },
      { type: 'text' },
      { type: 'group', children: ['e4'] },
      { type: 'text' },
      { type: 'text' },
    ]);
    expect(rootIds(document)).toEqual(['e0', 'e3', 'e5']);
    expect(remove(['e0'])(document).elements.map((e) => e.id)).toEqual(['e3', 'e4', 'e5']);
    expect(remove(['e4'])(document).elements.map((e) => e.id)).toEqual(['e0', 'e1', 'e2', 'e5']);
    expect(remove(['e1'])(document).elements[0]?.children).toEqual(['e2']);
  });
});

describe('undo and redo', () => {
  /** A small generator with a fixed seed: the same steps every time. */
  const numbers = (seed: number) => () => {
    seed = (seed * 1_103_515_245 + 12_345) % 2_147_483_648;
    return seed / 2_147_483_648;
  };

  it('SYN-U-068 Undoing everything gives the document of the start, doing it again the one of the end', () => {
    const start = documentOf(Array.from({ length: 20 }, (_, i) => ({ type: 'text', x: i * 10, w: 5 })));
    const next = numbers(7);
    let model: PlanModel = startModel(start);
    const seen = [model.document];
    for (let i = 0; i < 200; i += 1) {
      const id = `e${String(Math.floor(next() * 20))}`;
      const commands: Command[] = [
        moveBy([id], Math.round(next() * 50) + 1, 3),
        rotateBy([id], 15, { x: 0, y: 0 }),
        setPlan({ name: { en: String(i) }, location: next() > 0.5 ? 'here' : undefined, width: 100 + i, height: 90 }),
        ...(i % 25 === 24 ? [remove([id])] : []),
      ];
      const command = commands[Math.floor(next() * commands.length)];
      model = command === undefined ? model : run(model, 'step', command, { at: i });
      if (model.document !== seen.at(-1)) {
        seen.push(model.document);
      }
    }
    const end = model.document;
    for (const expected of seen.slice(0, -1).reverse()) {
      model = undo(model);
      expect(model.document).toEqual(expected);
    }
    expect(model.past).toBeUndefined();
    expect(undo(model)).toBe(model);
    while (model.future !== undefined) {
      model = redo(model);
    }
    expect(model.document).toEqual(end);
  });

  it('SYN-U-209 A key held down is one step; a pause or another key begins a new one', () => {
    const start = startModel(documentOf([{ type: 'text', x: 0, y: 0 }]));
    const nudge = (model: PlanModel, at: number, merge = 'right') =>
      run(model, 'move', moveBy(['e0'], 1, 0), { merge, at });
    const held = nudge(nudge(nudge(start, 0), 500), 1_400);
    expect(held.document.elements[0]?.x).toBe(3);
    expect(undo(held).document).toEqual(start.document);
    expect(undo(nudge(held, 5_000)).document.elements[0]?.x).toBe(3);
    expect(undo(nudge(held, 1_500, 'down')).document.elements[0]?.x).toBe(3);
  });

  it('SYN-U-210 A new step drops what was undone, and a command that changes nothing is no step', () => {
    const start = startModel(documentOf([{ type: 'text', x: 0, y: 0 }]));
    const undone = undo(run(start, 'move', moveBy(['e0'], 1, 0)));
    expect(redo(undone).document.elements[0]?.x).toBe(1);
    expect(run(undone, 'move', moveBy(['gone'], 1, 0))).toBe(undone);
    expect(run(undone, 'move', moveBy(['e0'], 5, 0)).future).toBeUndefined();
  });

  it('SYN-U-211 Undo selects what was selected, so that an element taken out is chosen again', () => {
    const start = select(startModel(documentOf([{ type: 'text' }, { type: 'text' }])), ['e1']);
    const removed = run(start, 'remove', remove(['e1']));
    expect(removed.selection).toEqual([]);
    expect(undo(removed).selection).toEqual(['e1']);
    expect(redo(undo(removed)).selection).toEqual([]);
  });
});
