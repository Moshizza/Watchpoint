import type { Schema } from '../api.ts';

export type LicenceState = 'valid' | 'ends' | 'over' | 'supportEnds' | 'supportOver' | 'revoked';

const day = 86_400_000;
/** The first reminder of a renewal goes out this long before the end (spec LPT §9.2). */
const soon = 90;

/** What a person should know about a licence. The last day counts whole, in UTC as in the licence itself. */
export function licenceState(licence: Schema['SiteLicence'], now = Date.now()): LicenceState {
  if (licence.revoked) {
    return 'revoked';
  }
  const left = Math.round((Date.parse(licence.until) - Math.floor(now / day) * day) / day);
  const support = licence.model === 'perpetual';
  if (left < 0) {
    return support ? 'supportOver' : 'over';
  }
  return left > soon ? 'valid' : support ? 'supportEnds' : 'ends';
}

export const quotaNames = ['deviceUnits', 'desktopSeats', 'webSeats', 'mobileUsers', 'nodes', 'remoteHosts'] as const;
