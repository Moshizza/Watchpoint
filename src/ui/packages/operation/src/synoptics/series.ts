/** The trend of one value over its window (spec SYN §7.2): history in buckets, then the live values that came after. */

export interface Sample {
  /** Milliseconds since 1970. */
  readonly time: number;
  /** `undefined` where the reading stopped being current: the line ends there. */
  readonly value: number | undefined;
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

/** The readings from after the history was asked for: what came before is in it, with its gaps. */
export const since = (live: readonly Sample[], asked: number): Sample[] => live.filter((s) => s.time >= asked);

/**
 * One value per bucket, the newest counting, drawn as steps: the old value holds until the new one. The history says for
 * every bucket which value held (spec HIS §7.1), so one without a point is a gap. Between two live readings the device
 * was followed: the value held, unless a reading in between was not current.
 */
export function trendOf(history: readonly Sample[], live: readonly Sample[], window: Window): Trend {
  const size = window.bucket * 1_000;
  const from = window.now - window.minutes * 60_000;
  const buckets = new Map<number, { readonly time: number; readonly value: number; readonly read: boolean }>();
  const ends: number[] = [];
  const samples = [...history.map((s) => ({ ...s, read: false })), ...live.map((s) => ({ ...s, read: true }))];
  for (const { time, value, read } of samples) {
    if (time >= from && time <= window.now) {
      if (value === undefined) {
        ends.push(time);
      } else {
        buckets.set(Math.floor(time / size), { time, value, read });
      }
    }
  }
  const sorted = [...buckets].sort((a, b) => a[0] - b[0]);
  if (sorted.length === 0) {
    return [];
  }
  const values = sorted.map(([, sample]) => sample.value);
  const low = window.min ?? Math.min(...values);
  const high = window.max ?? Math.max(...values);
  const runs: (readonly [number, number])[][] = [];
  let before: { readonly index: number; readonly time: number; readonly y: number; readonly read: boolean } | undefined;
  for (const [index, { time, value, read }] of sorted) {
    const x = rounded(unit((index * size - from) / (window.now - from)));
    const y = rounded(high > low ? unit((value - low) / (high - low)) : 0.5);
    const last = before;
    const joined =
      last !== undefined &&
      (index - last.index === 1 || (last.read && read)) &&
      !ends.some((end) => end >= last.time && end <= time);
    if (joined) {
      const run = runs.at(-1);
      if (y !== last.y) {
        run?.push([x, last.y]);
      }
      run?.push([x, y]);
    } else {
      runs.push([[x, y]]);
    }
    before = { index, time, y, read };
  }
  return runs;
}

/** A line with what {@link returned} needs to know of it. */
export interface Followable {
  readonly key: string;
  readonly device: string;
  /** Seconds of one bucket. */
  readonly bucket: number;
}

/**
 * The lines that are followed again after more than a bucket: what happened meanwhile was not appended, so their history
 * is to be asked for again. `left` keeps since when each line is not followed.
 */
export function returned<T extends Followable>(
  left: Map<string, number>,
  followed: ReadonlySet<string>,
  lines: readonly T[],
  now: number,
): T[] {
  const again: T[] = [];
  for (const line of lines) {
    const since = left.get(line.key);
    if (!followed.has(line.device)) {
      left.set(line.key, since ?? now);
    } else if (since !== undefined) {
      left.delete(line.key);
      if (now - since > line.bucket * 1_000) {
        again.push(line);
      }
    }
  }
  return again;
}

/**
 * Which requests are not needed any more: every line of one has an answer of a later request. Without this a screen that
 * pans for days keeps every request, and asks them all again after a lost connection.
 */
export function replaced(
  requests: readonly { readonly keys: readonly string[]; readonly answered: boolean }[],
): boolean[] {
  const newer = new Set<string>();
  const gone = requests.map(() => false);
  for (let i = requests.length - 1; i >= 0; i -= 1) {
    const request = requests[i];
    if (request !== undefined) {
      gone[i] = request.keys.every((key) => newer.has(key));
      if (request.answered) {
        request.keys.forEach((key) => newer.add(key));
      }
    }
  }
  return gone;
}
