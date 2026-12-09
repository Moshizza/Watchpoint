/** Overall state of a device (spec MOD §4.1), as it appears in the API and the live stream. */
export type OverallState =
  'unknown' | 'normal' | 'normalActive' | 'warning' | 'offline' | 'fault' | 'alarm' | 'maintenance' | 'disabled';

/** From the least to the most important state; `worstState` returns the last one present. */
export const overallStateOrder: readonly OverallState[] = [
  'disabled',
  'unknown',
  'normal',
  'normalActive',
  'maintenance',
  'warning',
  'offline',
  'fault',
  'alarm',
];

/** The most severe of `states` (`unknown` for an empty list; unrecognised values rank below every known state). */
export function worstState(states: Iterable<string>): OverallState {
  let worst: OverallState = 'unknown';
  let rank = -1;
  let seen = false;
  for (const state of states) {
    seen = true;
    const candidate = overallStateOrder.indexOf(state as OverallState);
    if (candidate > rank) {
      rank = candidate;
      worst = state as OverallState;
    }
  }
  return seen ? worst : 'unknown';
}
