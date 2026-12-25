import type { DrawItem, Shape } from './drawList.ts';

/** The most devices whose states are asked for at once (the server's limit of one subscription). */
export const maxDevices = 2_000;
/** The most zones whose counts are asked for. */
export const maxScopes = 500;

export interface Box {
  readonly left: number;
  readonly top: number;
  readonly right: number;
  readonly bottom: number;
}

/** The corners of a shape, relative to its item. */
function corners(shape: Shape): (readonly [number, number])[] {
  switch (shape.draw) {
    case 'line':
      return [...shape.points];
    case 'sector':
      return [
        [-shape.radius, -shape.radius],
        [shape.radius, shape.radius],
      ];
    case 'symbol':
      return [
        [-shape.size / 2, -shape.size / 2],
        [shape.size / 2, shape.size / 2],
      ];
    case 'text':
      return [
        [shape.x, shape.y],
        [shape.x + (shape.width ?? shape.size * shape.text.length), shape.y + shape.size],
      ];
    case 'rect':
      return [
        [shape.x, shape.y],
        [shape.x + shape.w, shape.y + shape.h],
      ];
    default:
      return [
        [0, 0],
        [shape.w, shape.h],
      ];
  }
}

/** The box of an item in plan units, turned and scaled as it is placed. */
export function boundsOf(item: DrawItem): Box {
  const { x, y, rotation, scale } = item.placement;
  const own = item.shapes.flatMap(corners);
  const xs = own.map((c) => c[0]);
  const ys = own.map((c) => c[1]);
  const turn = (rotation * Math.PI) / 180;
  const placed = [Math.min(...xs), Math.max(...xs)].flatMap((cx) =>
    [Math.min(...ys), Math.max(...ys)].map((cy) => [
      x + scale * (cx * Math.cos(turn) - cy * Math.sin(turn)),
      y + scale * (cx * Math.sin(turn) + cy * Math.cos(turn)),
    ]),
  );
  return {
    left: Math.min(...placed.map((p) => p[0] ?? 0)),
    top: Math.min(...placed.map((p) => p[1] ?? 0)),
    right: Math.max(...placed.map((p) => p[0] ?? 0)),
    bottom: Math.max(...placed.map((p) => p[1] ?? 0)),
  };
}

export interface Placed {
  readonly item: DrawItem;
  readonly box: Box;
}

export const place = (items: readonly DrawItem[]): Placed[] => items.map((item) => ({ item, box: boundsOf(item) }));

export interface Wanted {
  /** The devices whose states are asked for; none when there are too many. */
  readonly devices: readonly string[];
  /** The locations whose counts are asked for. */
  readonly locations: readonly string[];
  /** More devices are in view than can be followed: only zones are shown, with a hint to zoom in. */
  readonly tooMany: boolean;
}

/**
 * What is in view (spec SYN §7.2): the items that touch the screen with a 10 % margin and show at this zoom. A plain
 * scan: 20,000 boxes take about a millisecond.
 */
export function wantedIn(placed: readonly Placed[], view: Box, scale: number, symbolsFrom: number): Wanted {
  const mx = (view.right - view.left) / 10;
  const my = (view.bottom - view.top) / 10;
  const devices = new Set<string>();
  const locations = new Set<string>();
  for (const { item, box } of placed) {
    if (
      box.right < view.left - mx ||
      box.left > view.right + mx ||
      box.bottom < view.top - my ||
      box.top > view.bottom + my ||
      scale < item.minZoom ||
      scale > item.maxZoom
    ) {
      continue;
    }
    if (item.location !== undefined && locations.size < maxScopes) {
      locations.add(item.location);
    }
    if (scale >= symbolsFrom) {
      if (item.device !== undefined) {
        devices.add(item.device);
      }
      item.members.forEach((member) => devices.add(member));
    }
  }
  const tooMany = devices.size > maxDevices;
  return { devices: tooMany ? [] : [...devices], locations: [...locations], tooMany };
}
