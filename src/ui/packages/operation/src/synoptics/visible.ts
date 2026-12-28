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

/** The box of an item's shapes, before it is placed. */
export function ownBoundsOf(item: DrawItem): Box {
  const own = item.shapes.flatMap(corners);
  const xs = own.map((c) => c[0]);
  const ys = own.map((c) => c[1]);
  return { left: Math.min(...xs), top: Math.min(...ys), right: Math.max(...xs), bottom: Math.max(...ys) };
}

/** The box of an item in plan units, turned and scaled as it is placed. */
export function boundsOf(item: DrawItem): Box {
  const { x, y, rotation, scale } = item.placement;
  const own = ownBoundsOf(item);
  const turn = (rotation * Math.PI) / 180;
  const placed = [own.left, own.right].flatMap((cx) =>
    [own.top, own.bottom].map((cy) => [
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
  /** The devices whose states are asked for. */
  readonly devices: readonly string[];
  /** The locations whose counts are asked for. */
  readonly locations: readonly string[];
  /** More devices are in view than can be followed: only zones are shown, with a hint to zoom in. */
  readonly tooMany: boolean;
}

const devicesOf = (item: DrawItem) => [
  ...(item.device === undefined ? [] : [item.device]),
  ...item.members,
  ...(item.widget?.kind === 'chart' ? item.widget.series.map((s) => s.device) : []),
];

/**
 * The devices and zones of the items that touch the screen with a 10 % margin and show at this zoom. A plain scan:
 * 20,000 boxes take about a millisecond.
 */
export function seenIn(placed: readonly Placed[], view: Box, scale: number, symbolsFrom: number) {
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
      devicesOf(item).forEach((device) => devices.add(device));
    }
  }
  return { devices: [...devices], locations: [...locations] };
}

/** The ids of the sparklines on the screen at this zoom. */
export function trendsIn(placed: readonly Placed[], view: Box, scale: number): string[] {
  return placed
    .filter(
      ({ item, box }) =>
        (item.trend !== undefined || item.widget?.kind === 'chart') &&
        box.right >= view.left &&
        box.left <= view.right &&
        box.bottom >= view.top &&
        box.top <= view.bottom &&
        scale >= item.minZoom &&
        scale <= item.maxZoom,
    )
    .map(({ item }) => item.id);
}

/**
 * What is followed (spec SYN §7.2): every device and zone of the plan when they fit the limits, so that the list beside
 * the drawing is right about all of it and nothing is asked again while moving; else what is in view.
 */
export function wantedIn(placed: readonly Placed[], view: Box, scale: number, symbolsFrom: number): Wanted {
  const all = new Set(placed.flatMap((p) => devicesOf(p.item)));
  const zones = new Set(placed.flatMap((p) => (p.item.location === undefined ? [] : [p.item.location])));
  if (all.size <= maxDevices && zones.size <= maxScopes) {
    return { devices: [...all], locations: [...zones], tooMany: false };
  }
  const seen = seenIn(placed, view, scale, symbolsFrom);
  const tooMany = all.size > maxDevices && seen.devices.length > maxDevices;
  return {
    devices: all.size <= maxDevices ? [...all] : tooMany ? [] : seen.devices,
    locations: zones.size <= maxScopes ? [...zones] : seen.locations,
    tooMany,
  };
}
