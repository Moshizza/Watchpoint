import { afterEach, describe, expect, it, vi } from 'vitest';

import { createGestures, longPressMs } from './gestures.ts';
import { inReadingOrder, moveByKey, within } from './keyboard.ts';

const to = () => ({ zoomBy: vi.fn(), drag: vi.fn(), hold: vi.fn() });

afterEach(() => {
  vi.useRealTimers();
});

describe('touch', () => {
  it('SYN-U-052 zooms by the distance of two fingers around their middle, without dragging', () => {
    const calls = to();
    const gestures = createGestures(calls);
    gestures.start([
      { x: 0, y: 0 },
      { x: 100, y: 0 },
    ]);
    gestures.move([
      { x: 0, y: 0 },
      { x: 200, y: 0 },
    ]);
    gestures.end([]);
    expect(calls.zoomBy).toHaveBeenCalledWith(2, { x: 100, y: 0 });
    expect(calls.drag.mock.calls).toEqual([[false], [true]]);
  });

  it('SYN-U-186 does not take the lifting of a long press as a tap', () => {
    vi.useFakeTimers();
    const gestures = createGestures(to());
    gestures.start([{ x: 5, y: 5 }]);
    vi.advanceTimersByTime(longPressMs);
    gestures.end([]);
    expect(gestures.longPressed()).toBe(true);
    gestures.start([{ x: 5, y: 5 }]);
    gestures.end([]);
    expect(gestures.longPressed()).toBe(false);
    gestures.start([{ x: 5, y: 5 }]);
    vi.advanceTimersByTime(longPressMs);
    gestures.end([]);
    gestures.mouseDown();
    expect(gestures.longPressed()).toBe(false);
  });

  it('SYN-U-052 takes a finger held still as a long press, a moved or lifted one not', () => {
    vi.useFakeTimers();
    const calls = to();
    const gestures = createGestures(calls);
    gestures.start([{ x: 5, y: 5 }]);
    gestures.move([{ x: 50, y: 5 }]);
    vi.advanceTimersByTime(longPressMs);
    gestures.start([{ x: 5, y: 5 }]);
    gestures.end([]);
    vi.advanceTimersByTime(longPressMs);
    expect(calls.hold).not.toHaveBeenCalled();
    gestures.start([{ x: 5, y: 5 }]);
    vi.advanceTimersByTime(longPressMs);
    expect(calls.hold).toHaveBeenCalledWith({ x: 5, y: 5 });
  });
});

describe('the menu', () => {
  it('SYN-U-183 stays inside the drawing near its right or lower edge', () => {
    expect(within(100, 50, 400)).toBe(100);
    expect(within(390, 50, 400)).toBe(350);
    expect(within(-5, 50, 400)).toBe(0);
  });
});

describe('keys', () => {
  it('SYN-U-043 zooms, fits and pans, and leaves other keys alone', () => {
    const moves = { zoomBy: vi.fn(), fit: vi.fn(), panBy: vi.fn() };
    expect(['+', '-', '0', 'ArrowLeft', 'ArrowDown'].every((key) => moveByKey(key, moves))).toBe(true);
    expect(moveByKey('a', moves)).toBe(false);
    expect(moves.zoomBy.mock.calls).toEqual([[1.25], [0.8]]);
    expect(moves.fit).toHaveBeenCalledOnce();
    expect(moves.panBy.mock.calls).toEqual([
      [60, 0],
      [0, -60],
    ]);
  });

  it('SYN-U-043 orders elements row by row from the side the language starts at', () => {
    const at = (id: string, x: number, y: number) => ({ id, placement: { x, y, rotation: 0, scale: 1 } });
    const items = [at('c', 10, 200), at('b', 300, 12), at('a', 10, 0)];
    expect(inReadingOrder(items, false).map((i) => i.id)).toEqual(['a', 'b', 'c']);
    expect(inReadingOrder(items, true).map((i) => i.id)).toEqual(['b', 'a', 'c']);
  });
});
