/** The trend of one value over its window (spec SYN §7.2): history in buckets, then the live values that came after. */

export interface Sample {
  /** Milliseconds since 1970. */
  readonly time: number;
  readonly value: number;
}

export interface Window {
  readonly minutes: number;
  /** Seconds of one bucket. */
  readonly bucket: number;
  /** The right edge. */
  readonly now: number;
  readonly min: number | undefined;
  readonly max: number | undefined;
}

/** Points of the line in the box: x from the left and y from the bottom, both 0…1. One run between two gaps. */
export type Trend = readonly (readonly (readonly [number, number])[])[];

/** About a hundred points for the window. */
export const bucketSeconds = (minutes: number) => Math.max(1, Math.ceil((minutes * 60) / 100));

const unit = (value: number) => Math.min(1, Math.max(0, value));
const rounded = (value: number) => Math.round(value * 1_000) / 1_000;

/**
 * One value per bucket, the newest counting. A bucket without one breaks the line: nothing is drawn across a gap and no
 * value is made up for it.
 */
export function trendOf(history: readonly Sample[], live: readonly Sample[], window: Window): Trend {
  const size = window.bucket * 1_000;
  const from = window.now - window.minutes * 60_000;
  const buckets = new Map<number, number>();
  for (const { time, value } of [...history, ...live]) {
    if (time >= from && time <= window.now) {
      buckets.set(Math.floor(time / size), value);
    }
  }
  const sorted = [...buckets].sort((a, b) => a[0] - b[0]);
  if (sorted.length === 0) {
    return [];
  }
  const values = sorted.map(([, v]) => v);
  const low = window.min ?? Math.min(...values);
  const high = window.max ?? Math.max(...values);
  const runs: (readonly [number, number])[][] = [];
  let before: number | undefined;
  for (const [index, value] of sorted) {
    if (before === undefined || index !== before + 1) {
      runs.push([]);
    }
    before = index;
    runs
      .at(-1)
      ?.push([
        rounded(unit((index * size - from) / (window.now - from))),
        rounded(high > low ? unit((value - low) / (high - low)) : 0.5),
      ]);
  }
  return runs;
}
