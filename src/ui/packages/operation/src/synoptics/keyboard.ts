import type { DrawItem } from './drawList.ts';

/** How far an arrow key moves the plan, in screen pixels. */
const step = 60;

export interface Moves {
  zoomBy(factor: number): void;
  fit(): void;
  panBy(dx: number, dy: number): void;
}

/** Zoom and pan by key (spec SYN §7.3); false for a key that means nothing here. */
export function moveByKey(key: string, to: Moves): boolean {
  const pan: Readonly<Record<string, readonly [number, number]>> = {
    ArrowLeft: [step, 0],
    ArrowRight: [-step, 0],
    ArrowUp: [0, step],
    ArrowDown: [0, -step],
  };
  const by = pan[key];
  if (by !== undefined) {
    to.panBy(...by);
  } else if (key === '+' || key === '=') {
    to.zoomBy(1.25);
  } else if (key === '-') {
    to.zoomBy(0.8);
  } else if (key === '0') {
    to.fit();
  } else {
    return false;
  }
  return true;
}

/** Elements whose heights differ by less than this many plan units are read as one row. */
const rowHeight = 40;

/** Row by row from the top, each from the side the language starts at: the order of the list and so of Tab. */
export function inReadingOrder<T extends Pick<DrawItem, 'placement'>>(items: readonly T[], rtl: boolean): T[] {
  const row = (item: T) => Math.round(item.placement.y / rowHeight);
  return [...items].sort(
    (a, b) => row(a) - row(b) || (rtl ? b.placement.x - a.placement.x : a.placement.x - b.placement.x),
  );
}

/** Where a box of this size goes so that it stays within the frame: from `at`, moved back where it would stick out. */
export function within(at: number, size: number, frame: number): number {
  return Math.max(0, Math.min(at, frame - size));
}
