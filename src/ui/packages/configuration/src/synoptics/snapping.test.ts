import type { Box } from '@watchpoint/operation/synoptics';
import { describe, expect, it } from 'vitest';
import { snapperOf, ticksOf } from './snapping.ts';

const box = (left: number, top: number, width = 10, height = 10): Box => ({
  left,
  top,
  right: left + width,
  bottom: top + height,
});

describe('snapping', () => {
  it('SYN-U-062 a side or the middle goes to that of another element that is near, and the guide joins the two', () => {
    const snap = snapperOf([box(100, 0, 60), box(300, 200, 40, 40)], { snap: true });
    // Its left side is 3 from the left side of the first, its middle 2 from the middle of the second.
    expect(snap.box(box(103, 213), 5)).toEqual({
      dx: -3,
      dy: 2,
      guides: [
        { axis: 'x', at: 100, from: 0, to: 225 },
        { axis: 'y', at: 220, from: 100, to: 340 },
      ],
    });
    // The nearest one, on either side; what is further than the reach is left alone.
    expect(snap.box(box(158, 50), 5)).toMatchObject({ dx: 2, dy: 0 });
    expect(snap.box(box(140, 50), 5)).toEqual({ dx: 0, dy: 0, guides: [] });
  });

  it('SYN-U-265 with the grid the upper left corner goes to it, unless another element is near', () => {
    const snap = snapperOf([box(103, 500)], { snap: true, grid: 20 });
    expect(snap.box(box(47, 11), 5)).toEqual({ dx: -7, dy: 9, guides: [] });
    expect(snap.box(box(101, 11), 5)).toMatchObject({ dx: 2, dy: 9 });
    const only = snapperOf([box(103, 500)], { snap: false, grid: 20 });
    expect(only.box(box(101, 11), 5)).toEqual({ dx: -1, dy: 9, guides: [] });
    expect(snapperOf([box(103, 500)], { snap: false }).box(box(101, 11), 5)).toEqual({ dx: 0, dy: 0, guides: [] });
  });

  it('SYN-U-266 a point goes to the nearest line of each axis, and only of the axes asked for', () => {
    const snap = snapperOf([box(100, 100)], { snap: true, grid: 50 });
    expect(snap.point({ x: 112, y: 104 }, 5)).toMatchObject({ x: 110, y: 105 });
    expect(snap.point({ x: 160, y: 104 }, 5, { x: true, y: false })).toMatchObject({ x: 150, y: 104 });
    expect(snap.point({ x: 112, y: 104 }, 5, { x: false, y: true })).toMatchObject({ x: 112, y: 105 });
  });

  it('SYN-U-267 the rulers have round numbers, far enough apart to be read', () => {
    expect(ticksOf(0, 1_000, 1)).toEqual([0, 100, 200, 300, 400, 500, 600, 700, 800, 900, 1_000]);
    expect(ticksOf(-30, 45, 10)).toEqual([-30, -20, -10, 0, 10, 20, 30, 40]);
    for (const scale of [0.02, 0.13, 0.7, 1, 3.3, 20]) {
      const ticks = ticksOf(-500, 9_000, scale);
      const step = (ticks[1] ?? 0) - (ticks[0] ?? 0);
      expect(step * scale).toBeGreaterThanOrEqual(60);
      expect(step * scale).toBeLessThan(160);
    }
  });
});
