import { describe, expect, it } from 'vitest';

import { bucketSeconds, replaced, returned, trendOf, type Sample } from './series.ts';

const minute = 60_000;
/** Ten minutes of window, one minute per bucket. */
const window = { minutes: 10, bucket: 60, now: 10 * minute, min: undefined, max: undefined };
const at = (m: number, v: number): Sample => ({ time: m * minute, value: v });

describe('sparkline series', () => {
  it('SYN-U-039 asks for about a hundred points', () => {
    expect(bucketSeconds(1440)).toBe(864);
    expect(bucketSeconds(1)).toBe(1);
  });

  it('SYN-U-171 holds a value until the next one for up to an hour and a bucket, and leaves a longer pause as a gap', () => {
    // 100 minutes of window, one minute per bucket: 61 minutes apart are joined, 62 are not.
    const long = { ...window, minutes: 100, now: 100 * minute };
    expect(trendOf([at(10, 10), at(71, 20)], [], long)).toEqual([
      [
        [0.1, 0],
        [0.71, 0],
        [0.71, 1],
      ],
    ]);
    expect(trendOf([at(10, 10), at(72, 20)], [], long)).toEqual([[[0.1, 0]], [[0.72, 1]]]);
  });

  it('SYN-U-176 ends the line where a live reading stopped being current', () => {
    const trend = trendOf([at(2, 10)], [{ time: 3.5 * minute, value: undefined }, at(5, 20)], window);
    expect(trend).toEqual([[[0.2, 0]], [[0.5, 1]]]);
  });

  it('SYN-U-177 asks again for a line that was not followed for longer than one bucket', () => {
    const lines = [{ key: 'k', device: 'd', bucket: 60 }];
    const left = new Map<string, number>();
    expect(returned(left, new Set(), lines, 0)).toEqual([]);
    expect(returned(left, new Set(['d']), lines, 30_000)).toEqual([]);
    expect(returned(left, new Set(), lines, 100_000)).toEqual([]);
    expect(returned(left, new Set(), lines, 150_000)).toEqual([]);
    expect(returned(left, new Set(['d']), lines, 161_000)).toEqual(lines);
    expect(returned(left, new Set(['d']), lines, 999_000)).toEqual([]);
  });

  it('SYN-U-179 drops a request once every line in it has a newer answer', () => {
    const first = { keys: ['a', 'b'], answered: true };
    const again = (keys: string[], answered: boolean) => ({ keys, answered });
    expect(replaced([first, again(['a'], true)])).toEqual([false, false]);
    expect(replaced([first, again(['a', 'b'], false)])).toEqual([false, false]);
    expect(replaced([first, again(['a'], true), again(['b'], true)])).toEqual([true, false, false]);
  });

  it('SYN-U-172 appends live values to what was fetched, the newest of a bucket counting, and drops what left the window', () => {
    const trend = trendOf([at(-2, 99), at(8, 0)], [at(9, 5), at(9.5, 10)], window);
    expect(trend).toEqual([
      [
        [0.8, 0],
        [0.9, 0],
        [0.9, 1],
      ],
    ]);
  });

  it('SYN-U-173 uses the limits of the element and keeps values outside them on its edge', () => {
    const trend = trendOf([at(1, -5), at(2, 50), at(3, 500)], [], { ...window, min: 0, max: 100 });
    expect(trend[0]?.map((p) => p[1])).toEqual([0, 0, 0.5, 0.5, 1]);
  });

  it('SYN-U-174 draws a level value in the middle and nothing for no data', () => {
    expect(trendOf([at(1, 7)], [], window)).toEqual([[[0.1, 0.5]]]);
    expect(trendOf([], [], window)).toEqual([]);
  });
});
