import { describe, expect, it } from 'vitest';
import { planContent } from '../test-support/plans.tsx';
import { openDocument, type PlanDocument } from './document.ts';
import { add, elementOf, evenly, isComplete, usual, type Tool } from './drawing.ts';

const at = (x: number, y: number) => ({ x, y });
const documentOf = (layers: object[]) =>
  openDocument({ ...planContent('p1', [{ type: 'text', text: { en: 'A' } }]), layers }) as PlanDocument;

describe('what the drawing tools make', () => {
  it('SYN-U-057 a shape from corner to corner, whichever is drawn first, and a line as drawn', () => {
    const box = { type: 'shape', x: 10, y: 20, w: 40, h: 30, strokeWidth: 2 };
    expect(elementOf('rect', [at(50, 50), at(10, 20)], 1)).toEqual({ ...box, shape: 'rect' });
    expect(elementOf('ellipse', [at(10, 50), at(50, 20)], 1)).toEqual({ ...box, shape: 'ellipse' });
    // From right to left: the arrow still points where it was drawn to.
    expect(elementOf('arrow', [at(50, 20), at(10, 50)], 1)).toEqual({
      type: 'shape',
      shape: 'arrow',
      x: 10,
      y: 20,
      points: [
        [40, 0],
        [0, 30],
      ],
      strokeWidth: 2,
    });
  });

  it('SYN-U-348 a camera view goes from the camera to where it looks, and data of a device takes a box', () => {
    const from = at(50, 50);
    const view = (to: { x: number; y: number }) => elementOf('camera', [from, to], 1);
    expect(view(at(50, 20))).toEqual({ type: 'cameraCone', x: 50, y: 50, azimuth: 0, range: 30 });
    expect(view(at(80, 50))).toMatchObject({ x: 50, y: 50, azimuth: 90, range: 30 });
    expect(view(at(50, 80))).toMatchObject({ azimuth: 180 });
    expect(view(at(20, 50))).toMatchObject({ azimuth: 270 });
    expect(elementOf('data', [at(50, 50), at(10, 20)], 1)).toEqual({ type: 'value', x: 10, y: 20, w: 40, h: 30 });
  });

  it('SYN-U-058 a zone and a polygon need three corners, a line of several pieces two', () => {
    const corners = [at(5, 5), at(25, 5), at(25, 15)];
    expect(elementOf('zone', corners, 1)).toEqual({
      type: 'zone',
      x: 5,
      y: 5,
      points: [
        [0, 0],
        [20, 0],
        [20, 10],
      ],
    });
    const needs = (tool: Tool) => [1, 2, 3].filter((n) => isComplete(tool, corners.slice(0, n)));
    expect(needs('zone')).toEqual([3]);
    expect(needs('polygon')).toEqual([3]);
    expect(needs('polyline')).toEqual([2, 3]);
    // A corner given twice counts once.
    expect(isComplete('zone', [at(5, 5), at(25, 5), at(25, 5)])).toBe(false);
    expect(elementOf('zone', [at(5, 5), at(5, 5), at(25, 5)], 1)).toBeUndefined();
    expect(elementOf('rect', [at(5, 5), at(5, 50)], 1)).toBeUndefined();
  });

  it('SYN-U-280 lines, letters and what is put by a key have a size that is seen at this zoom', () => {
    // Of a large plan seen from far: ten units of it are one pixel.
    expect(elementOf('line', [at(0, 0), at(500, 0)], 10)).toMatchObject({ strokeWidth: 20 });
    expect(elementOf('text', [at(0, 0), at(3_000, 500)], 10)).toMatchObject({ type: 'text', w: 3_000, fontSize: 160 });
    for (const tool of ['rect', 'ellipse', 'line', 'arrow', 'polyline', 'polygon', 'zone', 'text'] as const) {
      const points = usual(tool, at(1_000, 1_000), 10);
      expect(isComplete(tool, points), tool).toBe(true);
      const xs = points.map((p) => p.x);
      expect(Math.max(...xs) - Math.min(...xs), tool).toBeGreaterThanOrEqual(1_000);
      expect((Math.max(...xs) + Math.min(...xs)) / 2, tool).toBe(1_000);
    }
    // Seen from near it is still a unit thick.
    expect(elementOf('line', [at(0, 0), at(5, 0)], 0.05)).toMatchObject({ strokeWidth: 1 });
  });

  it('SYN-U-281 with Shift a box is a square and a line goes in steps of 45 degrees', () => {
    expect(evenly('rect', at(10, 10), at(40, -10))).toEqual(at(40, -20));
    expect(evenly('ellipse', at(10, 10), at(0, 15))).toEqual(at(0, 20));
    const level = evenly('line', at(0, 0), at(100, 8));
    expect(level.y).toBeCloseTo(0);
    const slope = evenly('zone', at(0, 0), at(100, 80));
    expect(slope.x).toBeCloseTo(slope.y);
  });

  it('SYN-U-282 a new element is the uppermost of the uppermost free layer; without one nothing is added', () => {
    const element = { type: 'zone', points: [] };
    const layers = [
      { id: 'l', name: {} },
      { id: 'free', name: {} },
      { id: 'k', name: {}, locked: true },
    ];
    const document = documentOf(layers);
    expect(add(element, 'new')(document).elements.at(-1)).toEqual({ ...element, id: 'new', layer: 'free' });
    const locked = documentOf([{ id: 'l', name: {}, locked: true }]);
    expect(add(element, 'new')(locked)).toBe(locked);
  });
});
