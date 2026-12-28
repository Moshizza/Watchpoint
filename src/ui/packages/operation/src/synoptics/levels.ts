import { isRecord, num, str, type Fields } from './document.ts';

/** Between which numbers a gauge or a bar goes, and from which on it has another colour (spec SYN §4.1). */
export interface Range {
  readonly min: number;
  readonly max: number;
  readonly thresholds: readonly { readonly value: number; readonly colour: string }[];
}

/** How far a reading is between its ends, 0…1, and the colour of the highest limit it has reached. */
export interface Level {
  readonly part: number;
  readonly colour: string | undefined;
}

/** From 0 to 100 when the element does not say. */
export const rangeOf = (e: Fields): Range => ({
  min: num(e.min, 0),
  max: num(e.max, 100),
  thresholds: (Array.isArray(e.thresholds) ? e.thresholds : []).flatMap((one) => {
    const limit = isRecord(one) ? (one as Readonly<Record<string, unknown>>) : {};
    const [value, colour] = [limit['value'], str(limit['colour'])];
    return typeof value === 'number' && colour !== undefined ? [{ value, colour }] : [];
  }),
});

/** `undefined` for what is no number, and between ends that are none. */
export function levelOf({ min, max, thresholds }: Range, value: unknown): Level | undefined {
  if (typeof value !== 'number' || !Number.isFinite(value) || max <= min) {
    return undefined;
  }
  const reached = thresholds.filter((limit) => limit.value <= value).sort((a, b) => b.value - a.value);
  return { part: Math.min(1, Math.max(0, (value - min) / (max - min))), colour: reached[0]?.colour };
}
