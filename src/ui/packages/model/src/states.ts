/** Overall state of a device (spec MOD §4.1), as it appears in the API and the live stream. */
export type OverallState =
  'unknown' | 'normal' | 'normalActive' | 'warning' | 'offline' | 'fault' | 'alarm' | 'maintenance' | 'disabled';

/**
 * How much a state of one device matters for a group of devices (place, zone, list), least first; `worstState` returns the
 * last one present. `unknown` is above the calm states: a group does not look well while a part of it is not seen.
 */
export const overallStateOrder: readonly OverallState[] = [
  'disabled',
  'normal',
  'normalActive',
  'unknown',
  'maintenance',
  'warning',
  'offline',
  'fault',
  'alarm',
];

/** The state of a group with devices in `states` (`unknown` for an empty list; unrecognised values rank below every known state). */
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
