import { freeLayer } from './clipboard.ts';
import { place, tidy } from './commands.ts';
import type { PlanElement } from './document.ts';
import type { Command } from './history.ts';
import type { At } from './picking.ts';

export const tools = [
  'rect',
  'ellipse',
  'line',
  'arrow',
  'polyline',
  'polygon',
  'zone',
  'text',
  'link',
  'image',
  'icon',
  'widget',
  'data',
  'camera',
  'command',
  'automation',
  // Makes no element: its two points are asked for the way between them.
  'scale',
] as const;
export type Tool = (typeof tools)[number];

/** How a tool is used: a box or a line is dragged, corners are given one by one. */
export type Way = 'box' | 'line' | 'corners';
const ways: Readonly<Record<Tool, Way>> = {
  rect: 'box',
  ellipse: 'box',
  text: 'box',
  link: 'box',
  image: 'box',
  icon: 'box',
  widget: 'box',
  data: 'box',
  command: 'box',
  automation: 'box',
  line: 'line',
  arrow: 'line',
  // From the camera to where it looks.
  camera: 'line',
  scale: 'line',
  polyline: 'corners',
  polygon: 'corners',
  zone: 'corners',
};
export const wayOf = (tool: Tool): Way => ways[tool];
/** Whether its last corner is joined to its first one. */
export const isClosed = (tool: Tool) => tool === 'polygon' || tool === 'zone';

/** An element that has no place in a plan yet. */
export type NewElement = Omit<PlanElement, 'id' | 'layer'>;

/** The most corners an element has (`schemas/synoptic.schema.json`). */
export const mostCorners = 500;

/** On the screen, in pixels, at the zoom at which it is drawn. */
const usualSize = { width: 120, height: 80 };
const lineWidth = 2;
const letters = 16;
/** So many pixels as units of the plan; whole ones, and never thinner than one. */
const units = (pixels: number, unit: number) => Math.max(1, Math.round(pixels * unit));

/** Whether two points are one, as they are stored. */
export const samePlace = (a: At | undefined, b: At | undefined) =>
  a !== undefined && b !== undefined && tidy(a.x) === tidy(b.x) && tidy(a.y) === tidy(b.y);
const distinct = (points: readonly At[]) => points.filter((p, i) => !samePlace(p, points[i - 1]));

const boundsOf = (points: readonly At[]) => {
  const [xs, ys] = [points.map((p) => p.x), points.map((p) => p.y)];
  const [x, y] = [Math.min(...xs), Math.min(...ys)];
  return { x, y, w: Math.max(...xs) - x, h: Math.max(...ys) - y };
};

/** Whether these points are enough for an element. */
export function isComplete(tool: Tool, points: readonly At[]): boolean {
  if (wayOf(tool) === 'box') {
    const { w, h } = boundsOf(points);
    return points.length > 1 && w >= 1 && h >= 1;
  }
  return distinct(points).length >= (isClosed(tool) ? 3 : 2);
}

/**
 * The element a tool makes of the points that were given; `unit` is how much of the plan one pixel of the screen shows,
 * so that lines and letters are seen where they are drawn. `undefined` for points that are not enough.
 */
export function elementOf(tool: Tool, points: readonly At[], unit: number): NewElement | undefined {
  if (!isComplete(tool, points)) {
    return undefined;
  }
  const { x, y, w, h } = boundsOf(points);
  const at = { x: place(x), y: place(y) };
  if (tool === 'camera') {
    const [from, to] = [points[0], points.at(-1)] as [At, At];
    const [dx, dy] = [to.x - from.x, to.y - from.y];
    // As a compass: 0 is up, clockwise.
    const azimuth = tidy(((Math.atan2(dx, -dy) * 180) / Math.PI + 360) % 360);
    return {
      type: 'cameraCone',
      x: place(from.x),
      y: place(from.y),
      azimuth,
      range: tidy(Math.hypot(dx, dy)),
    } as NewElement;
  }
  const strokeWidth = units(lineWidth, unit);
  if (tool === 'text') {
    return { type: 'text', ...at, w: place(w), fontSize: units(letters, unit) };
  }
  if (tool === 'rect' || tool === 'ellipse') {
    return { type: 'shape', shape: tool, ...at, w: place(w), h: place(h), strokeWidth };
  }
  if (tool === 'link' || tool === 'image' || tool === 'icon' || tool === 'widget') {
    return { type: tool, ...at, w: place(w), h: place(h) };
  }
  if (tool === 'data') {
    return { type: 'value', ...at, w: place(w), h: place(h) };
  }
  if (tool === 'command' || tool === 'automation') {
    return { type: `${tool}Button`, ...at, w: place(w), h: place(h) };
  }
  const corners = distinct(points).map((p) => [place(p.x - x), place(p.y - y)]);
  return tool === 'zone'
    ? { type: 'zone', ...at, points: corners }
    : { type: 'shape', shape: tool === 'scale' ? 'line' : tool, ...at, points: corners, strokeWidth };
}

/** The points of an element of the usual size around a place: for a tool that is used by key, or with a click. */
export function usual(tool: Tool, middle: At, unit: number): At[] {
  const [dx, dy] = [units(usualSize.width / 2, unit), units(usualSize.height / 2, unit)];
  const at = (x: -1 | 0 | 1, y: -1 | 0 | 1) => ({ x: middle.x + x * dx, y: middle.y + y * dy });
  switch (wayOf(tool)) {
    case 'box':
      return [at(-1, -1), at(1, 1)];
    case 'line':
      return [at(-1, 0), at(1, 0)];
    case 'corners':
      return isClosed(tool) ? [at(-1, -1), at(1, -1), at(1, 1), at(-1, 1)] : [at(-1, 1), at(0, -1), at(1, 1)];
  }
}

/** Where a point goes with Shift: a box becomes a square, a line goes in steps of 45 degrees. */
export function evenly(tool: Tool, from: At, to: At): At {
  const [dx, dy] = [to.x - from.x, to.y - from.y];
  if (wayOf(tool) === 'box') {
    const side = Math.max(Math.abs(dx), Math.abs(dy));
    return { x: from.x + (dx < 0 ? -side : side), y: from.y + (dy < 0 ? -side : side) };
  }
  const step = Math.PI / 4;
  const angle = Math.round(Math.atan2(dy, dx) / step) * step;
  const length = Math.hypot(dx, dy);
  return { x: from.x + length * Math.cos(angle), y: from.y + length * Math.sin(angle) };
}

/** Puts a new element over everything else, on the uppermost layer that is free. */
export const add =
  (element: NewElement, id: string): Command =>
  (document) => {
    const layer = freeLayer(document);
    return layer === undefined
      ? document
      : { ...document, elements: [...document.elements, { ...element, id, layer } as PlanElement] };
  };
