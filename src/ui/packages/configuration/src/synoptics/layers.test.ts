import { describe, expect, it } from 'vitest';
import { planContent } from '../test-support/plans.tsx';
import { cornersOn, moveCorner, removeCorner, splitCorner } from './corners.ts';
import { openDocument, type PlanDocument } from './document.ts';
import { redo, run, startModel, undo } from './history.ts';
import { addLayer, moveLayer, removeLayer, setLayer, toLayer } from './layers.ts';

const documentOf = (elements: object[], layers: object[] = [{ id: 'l', name: { en: 'Plan' } }]) =>
  openDocument({ ...planContent('p1', elements), layers }) as PlanDocument;
const layered = () =>
  documentOf(
    [{ type: 'text' }, { type: 'group', children: ['e0'] }, { type: 'text', layer: 'k' }],
    [
      { id: 'l', name: { en: 'Below' }, later: 'kept' },
      { id: 'k', name: { en: 'Above' } },
    ],
  );
const ids = (document: PlanDocument) => document.layers.map((l) => l.id);

describe('the layers of a plan', () => {
  it('SYN-U-071 adds a layer on top, changes it and puts it elsewhere; what nobody knows stays', () => {
    const start = layered();
    const added = addLayer('new', { name: { en: 'Doors' }, minZoom: undefined, maxZoom: undefined })(start);
    expect(added.layers.at(-1)).toEqual({ id: 'new', name: { en: 'Doors' } });
    const changed = setLayer('l', { name: { en: 'Walls' }, minZoom: 0.5, maxZoom: 2, visible: false, locked: true })(
      added,
    );
    expect(changed.layers[0]).toEqual({
      id: 'l',
      name: { en: 'Walls' },
      later: 'kept',
      minZoom: 0.5,
      maxZoom: 2,
      visible: false,
      locked: true,
    });
    // As it was before: what is usual is not written.
    const back = setLayer('l', {
      name: { en: 'Below' },
      minZoom: undefined,
      maxZoom: undefined,
      visible: true,
      locked: false,
    });
    expect(back(changed).layers[0]).toEqual(start.layers[0]);
    expect(ids(moveLayer('new', -1)(added))).toEqual(['l', 'new', 'k']);
    expect(moveLayer('new', 1)(added)).toBe(added);
    // Undone and done again as one step each.
    const model = run(startModel(start), 'layer', moveLayer('l', 1));
    expect(ids(model.document)).toEqual(['k', 'l']);
    expect(undo(model).document).toEqual(start);
    expect(redo(undo(model)).document).toEqual(model.document);
  });

  it('SYN-U-299 a layer is removed only when it is empty, and never the last one', () => {
    const start = layered();
    expect(removeLayer('k')(start)).toBe(start);
    const empty = toLayer(['e2'], 'l')(start);
    expect(ids(removeLayer('k')(empty))).toEqual(['l']);
    const single = documentOf([]);
    expect(removeLayer('l')(single)).toBe(single);
  });

  it('SYN-U-300 a group goes to another layer with what is in it; nothing goes from or to a locked one', () => {
    const start = layered();
    expect(toLayer(['e1'], 'k')(start).elements.map((e) => e.layer)).toEqual(['k', 'k', 'k']);
    expect(toLayer(['e2'], 'k')(start)).toBe(start);
    for (const id of ['l', 'k']) {
      const locked = setLayer(id, { locked: true })(start);
      expect(toLayer(['e1'], 'k')(locked)).toBe(locked);
    }
    expect(toLayer(['e1'], 'gone')(start)).toBe(start);
  });
});

describe('the corners of a line or an area', () => {
  const points = [
    [0, 0],
    [40, 0],
    [40, 30],
  ];
  const element = (more: object = {}) => ({ type: 'zone', x: 100, y: 50, points, ...more });
  const pointsOf = (document: PlanDocument) => document.elements[0]?.points;

  it('SYN-U-301 moves one corner by a way on the plan, also of what is turned and enlarged, and no other', () => {
    expect(pointsOf(moveCorner('e0', 1, 5, -10)(documentOf([element()])))).toEqual([
      [0, 0],
      [45, -10],
      [40, 30],
    ]);
    const turned = documentOf([element({ rotation: 90, scale: 2 })]);
    const before = cornersOn(turned.elements[0]);
    // A quarter turn: to the right on the plan is down in the element, whose units are twice as large.
    const after = cornersOn(moveCorner('e0', 1, 10, 0)(turned).elements[0]);
    expect(after[1]?.x).toBeCloseTo((before[1]?.x ?? 0) + 10);
    expect(after[1]?.y).toBeCloseTo(before[1]?.y ?? 0);
    expect([after[0], after[2]]).toEqual([before[0], before[2]]);
    const locked = documentOf([element({ locked: true })]);
    expect(moveCorner('e0', 1, 5, 5)(locked)).toBe(locked);
    expect(cornersOn(documentOf([{ type: 'shape', shape: 'rect', w: 5, h: 5 }]).elements[0])).toEqual([]);
  });

  it('SYN-U-302 adds a corner in the middle of what follows, and leaves as many as the element needs', () => {
    const start = documentOf([element()]);
    expect(pointsOf(splitCorner('e0', 0)(start))).toEqual([
      [0, 0],
      [20, 0],
      [40, 0],
      [40, 30],
    ]);
    // After the last one of an area comes the first one again.
    expect(pointsOf(splitCorner('e0', 2)(start))).toEqual([...points, [20, 15]]);
    expect(removeCorner('e0', 1)(start)).toBe(start);
    expect(pointsOf(removeCorner('e0', 1)(splitCorner('e0', 0)(start)))).toEqual(points);
    const line = documentOf([element({ type: 'shape', shape: 'polyline' })]);
    expect(pointsOf(removeCorner('e0', 1)(line))).toEqual([
      [0, 0],
      [40, 30],
    ]);
    // Behind the end of a line there is nothing to be in the middle of.
    expect(splitCorner('e0', 2)(line)).toBe(line);
  });
});
