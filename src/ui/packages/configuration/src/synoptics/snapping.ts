import type { Box } from '@watchpoint/operation/synoptics';
import type { At } from './picking.ts';

/** What helps to place elements. It belongs to the person, not to the plan. */
export interface Aids {
  /** Elements go to the lines of the others. */
  readonly snap: boolean;
  /** The distance of the lines of the grid, in units of the plan; without one there is no grid. */
  readonly grid?: Grid | undefined;
}

/** One distance, or that of the columns and of the rows (a dashboard). */
export type Grid = number | { readonly x: number; readonly y: number };
export const stepOf = (grid: Grid | undefined, axis: 'x' | 'y') => (typeof grid === 'object' ? grid[axis] : grid);

/** A line that shows what an element was lined up with. */
export interface Guide {
  readonly axis: 'x' | 'y';
  readonly at: number;
  /** From where to where, along the other axis. */
  readonly from: number;
  readonly to: number;
}

interface Line {
  readonly at: number;
  readonly from: number;
  readonly to: number;
}

type Axis = 'x' | 'y';
const across = (box: Box, axis: Axis) =>
  axis === 'x' ? ([box.left, box.right] as const) : ([box.top, box.bottom] as const);
/** Both sides and the middle. */
const linesOf = (box: Box, axis: Axis): readonly number[] => {
  const [low, high] = across(box, axis);
  return [low, (low + high) / 2, high];
};
const other = (axis: Axis): Axis => (axis === 'x' ? 'y' : 'x');

/** The line next to a place, of a list in order. */
function nearest(lines: readonly Line[], at: number): Line | undefined {
  let [low, high] = [0, lines.length];
  while (low < high) {
    const middle = (low + high) >> 1;
    if ((lines[middle]?.at ?? Infinity) < at) {
      low = middle + 1;
    } else {
      high = middle;
    }
  }
  const [below, above] = [lines[low - 1], lines[low]];
  return below !== undefined && (above === undefined || at - below.at <= above.at - at) ? below : above;
}

/**
 * Finds where something that is moved belongs: the sides and middles of the elements that stay come first, then the grid.
 * Made once for a movement, so that each step of it is quick with thousands of elements.
 */
export function snapperOf(others: readonly Box[], aids: Aids) {
  const lines = (axis: Axis): Line[] =>
    aids.snap
      ? others
          .flatMap((box) => {
            const [from, to] = across(box, other(axis));
            return linesOf(box, axis).map((at) => ({ at, from, to }));
          })
          .sort((a, b) => a.at - b.at)
      : [];
  const known = { x: lines('x'), y: lines('y') };
  const toGrid = (at: number, axis: Axis) => {
    const step = stepOf(aids.grid, axis);
    return step === undefined || step <= 0 ? 0 : Math.round(at / step) * step - at;
  };

  /** How far to go along one axis, and the line that was found. The first of these places decides about the grid. */
  const along = (axis: Axis, places: readonly number[], reach: number) => {
    let best: { by: number; line: Line } | undefined;
    for (const at of places) {
      const line = nearest(known[axis], at);
      const by = line === undefined ? Infinity : line.at - at;
      if (line !== undefined && Math.abs(by) <= reach && (best === undefined || Math.abs(by) < Math.abs(best.by))) {
        best = { by, line };
      }
    }
    return best ?? { by: toGrid(places[0] ?? 0, axis), line: undefined };
  };

  return {
    /** How far a box is moved on, with the guides to show then. */
    box(box: Box, reach: number): { readonly dx: number; readonly dy: number; readonly guides: readonly Guide[] } {
      const x = along('x', linesOf(box, 'x'), reach);
      const y = along('y', linesOf(box, 'y'), reach);
      const by = { x: x.by, y: y.by };
      const guides = (['x', 'y'] as const).flatMap((axis): Guide[] => {
        const line = (axis === 'x' ? x : y).line;
        const [from, to] = across(box, other(axis));
        const moved = by[other(axis)];
        return line === undefined
          ? []
          : [{ axis, at: line.at, from: Math.min(line.from, from + moved), to: Math.max(line.to, to + moved) }];
      });
      return { dx: x.by, dy: y.by, guides };
    },
    /** Where a point goes; an axis that is not asked for stays. */
    point(at: At, reach: number, axes = { x: true, y: true }): At & { readonly guides: readonly Guide[] } {
      const x = axes.x ? along('x', [at.x], reach) : { by: 0, line: undefined };
      const y = axes.y ? along('y', [at.y], reach) : { by: 0, line: undefined };
      const to = { x: at.x + x.by, y: at.y + y.by };
      const guide = (axis: Axis, line: Line | undefined): Guide[] =>
        line === undefined
          ? []
          : [{ axis, at: line.at, from: Math.min(line.from, to[other(axis)]), to: Math.max(line.to, to[other(axis)]) }];
      return { ...to, guides: [...guide('x', x.line), ...guide('y', y.line)] };
    },
  };
}

export type Snapper = ReturnType<typeof snapperOf>;

/** The numbers of a ruler are at least this many pixels apart. */
const apart = 60;

/** The round numbers from one place to another at a zoom: steps of 1, 2 or 5 and their tenfolds. */
export function ticksOf(from: number, to: number, scale: number): number[] {
  const least = apart / scale;
  const ten = 10 ** Math.floor(Math.log10(least));
  const step = [1, 2, 5, 10].map((n) => n * ten).find((n) => n >= least * (1 - 1e-9)) ?? 10 * ten;
  const ticks: number[] = [];
  for (let n = Math.ceil(from / step); n * step <= to; n += 1) {
    // Without the noise of the sum: 0.1 + 0.2.
    ticks.push(Number((n * step).toPrecision(12)) + 0);
  }
  return ticks;
}
