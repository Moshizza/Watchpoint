import {
  boundsOf,
  drawList,
  ownBoundsOf,
  readPlan,
  type Box,
  type DrawItem,
  type Point,
} from '@watchpoint/operation/synoptics';
import type { Handle } from './commands.ts';
import { childrenOf, type PlanDocument } from './document.ts';

export interface At {
  readonly x: number;
  readonly y: number;
}

/** What is drawn of the element a person selects: of a group everything in it. */
export interface Drawn {
  readonly item: DrawItem;
  /** The element that is selected when this is clicked. */
  readonly root: string;
  readonly box: Box;
}

/** The outermost group of each element, or itself. */
export function rootsOf(document: PlanDocument): ReadonlyMap<string, string> {
  const parent = new Map(document.elements.flatMap((e) => childrenOf(e).map((child) => [child, e.id] as const)));
  return new Map(
    document.elements.map((e) => {
      let at = e.id;
      const seen = new Set<string>();
      for (let above = parent.get(at); above !== undefined && !seen.has(above); above = parent.get(at)) {
        seen.add(above);
        at = above;
      }
      return [e.id, at];
    }),
  );
}

/** A part of a smart symbol has the id of its element and its number (`<id>/<n>`). */
export const elementIdOf = (item: DrawItem) => item.id.split('/')[0] ?? item.id;

export function drawnOf(document: PlanDocument, items: readonly DrawItem[]): Drawn[] {
  const roots = rootsOf(document);
  return items.map((item) => {
    const id = elementIdOf(item);
    return { item, root: roots.get(id) ?? id, box: boundsOf(item) };
  });
}

/** The box of each element that is drawn, of a group around everything in it, by the id it is selected with. */
export function boxesOf(document: PlanDocument): ReadonlyMap<string, Box> {
  const plan = readPlan(document);
  const words = { culture: 'en', words: { deleted: '', unavailable: '', broken: '' } };
  const boxes = new Map<string, Box>();
  for (const { root, box } of plan === undefined ? [] : drawnOf(document, drawList(plan, words))) {
    const before = boxes.get(root);
    boxes.set(root, before === undefined ? box : (unionOf([before, box]) ?? box));
  }
  return boxes;
}

export function unionOf(boxes: Iterable<Box>): Box | undefined {
  let all: Box | undefined;
  for (const box of boxes) {
    all =
      all === undefined
        ? box
        : {
            left: Math.min(all.left, box.left),
            top: Math.min(all.top, box.top),
            right: Math.max(all.right, box.right),
            bottom: Math.max(all.bottom, box.bottom),
          };
  }
  return all;
}

function distance([px, py]: Point, [ax, ay]: Point, [bx, by]: Point): number {
  const [dx, dy] = [bx - ax, by - ay];
  const along = dx === 0 && dy === 0 ? 0 : ((px - ax) * dx + (py - ay) * dy) / (dx * dx + dy * dy);
  const t = Math.min(1, Math.max(0, along));
  return Math.hypot(px - ax - t * dx, py - ay - t * dy);
}

function inside([px, py]: Point, corners: readonly Point[]): boolean {
  let within = false;
  corners.forEach(([ax, ay], i) => {
    const [bx, by] = corners[(i + 1) % corners.length] ?? [ax, ay];
    if (ay > py !== by > py && px < ((bx - ax) * (py - ay)) / (by - ay) + ax) {
      within = !within;
    }
  });
  return within;
}

const cornersOf = (box: Box): Point[] => [
  [box.left, box.top],
  [box.right, box.top],
  [box.right, box.bottom],
  [box.left, box.bottom],
];

function nearEdge(at: Point, corners: readonly Point[], closed: boolean, reach: number): boolean {
  return corners.some((corner, i) => {
    const next = corners[i + 1] ?? (closed ? corners[0] : undefined);
    return next !== undefined && distance(at, corner, next) <= reach;
  });
}

/** Whether a point on the plan touches an item. An outline without a filling is touched at its line, not inside it. */
export function touches(item: DrawItem, at: At, reach: number): boolean {
  const { x, y, rotation, scale } = item.placement;
  const turn = (-rotation * Math.PI) / 180;
  const [dx, dy] = [(at.x - x) / scale, (at.y - y) / scale];
  const own: Point = [dx * Math.cos(turn) - dy * Math.sin(turn), dx * Math.sin(turn) + dy * Math.cos(turn)];
  const near = reach / scale;
  const [shape] = item.shapes;
  if (shape?.draw === 'line') {
    return (
      (shape.closed && shape.fill !== undefined && inside(own, shape.points)) ||
      nearEdge(own, shape.points, shape.closed, near + (shape.strokeWidth ?? 0) / 2)
    );
  }
  const corners = cornersOf(ownBoundsOf(item));
  const outline = (shape?.draw === 'rect' || shape?.draw === 'ellipse') && shape.fill === undefined;
  return nearEdge(own, corners, true, near) || (!outline && inside(own, corners));
}

/** The element under a point, the uppermost first. */
export function pick(drawn: readonly Drawn[], at: At, reach: number): string | undefined {
  return drawn.findLast(({ item }) => touches(item, at, reach))?.root;
}

/** The elements that lie wholly in a box, so that a room around them is not selected with them. */
export function within(drawn: readonly Drawn[], box: Box): string[] {
  const roots = new Map<string, boolean>();
  for (const { root, box: own } of drawn) {
    const holds = own.left >= box.left && own.right <= box.right && own.top >= box.top && own.bottom <= box.bottom;
    roots.set(root, holds && roots.get(root) !== false);
  }
  return [...roots].filter(([, holds]) => holds).map(([root]) => root);
}

/** The box around the selection, as it is drawn: that of one element turns with it. */
export interface Frame extends Box {
  readonly x: number;
  readonly y: number;
  readonly rotation: number;
}

/** `single`: the one item that is pulled by its sides; several elements, or a group, are scaled as a whole. */
export function frameOf(
  drawn: readonly Drawn[],
  selection: readonly string[],
): { readonly frame: Frame; readonly single: DrawItem | undefined } | undefined {
  const chosen = new Set(selection);
  const parts = drawn.filter((d) => chosen.has(d.root));
  const [first] = parts;
  if (first !== undefined && parts.length === 1 && first.item.id === first.root) {
    const { x, y, rotation, scale } = first.item.placement;
    const own = ownBoundsOf(first.item);
    const frame = {
      x,
      y,
      rotation,
      left: own.left * scale,
      top: own.top * scale,
      right: own.right * scale,
      bottom: own.bottom * scale,
    };
    return { frame, single: first.item };
  }
  const all = unionOf(parts.map((p) => p.box));
  return all === undefined ? undefined : { frame: { x: 0, y: 0, rotation: 0, ...all }, single: undefined };
}

/** A point of the frame on the plan; -1, 0, 1 of each side as for a handle. */
export function onFrame(frame: Frame, handle: Handle, further = 0): At {
  const part = (at: number, low: number, high: number) => (at === 0 ? (low + high) / 2 : at < 0 ? low : high);
  const x = part(handle.x, frame.left, frame.right);
  const y = part(handle.y, frame.top, frame.bottom) - further;
  const turn = (frame.rotation * Math.PI) / 180;
  return {
    x: frame.x + x * Math.cos(turn) - y * Math.sin(turn),
    y: frame.y + x * Math.sin(turn) + y * Math.cos(turn),
  };
}

const sides: readonly Handle[] = ([-1, 0, 1] as const).flatMap((y) =>
  ([-1, 0, 1] as const).flatMap((x) => (x === 0 && y === 0 ? [] : [{ x, y }])),
);

/** The handles offered: only corners where both sides change together. */
export const handlesOf = (corners: boolean): readonly Handle[] =>
  corners ? sides.filter((h) => h.x !== 0 && h.y !== 0) : sides;
