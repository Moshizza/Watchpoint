import { localize, type LocalizedName } from '@watchpoint/model';
import { maybeText, maybeTime, num, text, time, type Raw } from '../commands/model.ts';

/** Alarm states (ALM §7.1), camel-cased as the API sends them. */
export type AlarmState = 'active' | 'acknowledged' | 'activeResolved' | 'resolved' | 'shelved' | 'closed';

export const alarmStates: readonly AlarmState[] = [
  'active',
  'acknowledged',
  'activeResolved',
  'resolved',
  'shelved',
  'closed',
];

/** Default priority bands of the site (ALM §4.5): 1 is the most urgent. */
export const defaultBands = [
  { name: 'critical', min: 1, max: 99 },
  { name: 'high', min: 100, max: 299 },
  { name: 'medium', min: 300, max: 599 },
  { name: 'low', min: 600, max: 899 },
  { name: 'info', min: 900, max: 1000 },
] as const;

export type BandName = (typeof defaultBands)[number]['name'];

/** Rank of a band, 0 = most urgent; an unknown (site-defined) band ranks last. */
export function bandRank(band: string): number {
  const index = defaultBands.findIndex((b) => b.name === band);
  return index < 0 ? defaultBands.length : index;
}

/** An open alarm as the `alarms` topic and `GET /alarms` carry it (`AlarmDto`, ALM §8). */
export interface AlarmItem {
  id: string;
  ruleId: string;
  ruleKey: string;
  device: string | null;
  state: AlarmState;
  priority: number;
  band: string;
  titleKey: string;
  titleArgs: Record<string, string>;
  raisedAt: string;
  lastOccurrenceAt: string;
  count: number;
  conditionActive: boolean;
  acknowledgedAt: string | null;
  acknowledgedBy: string | null;
  ownerUser: string | null;
  ownerGroup: string | null;
  shelvedUntil: string | null;
  procedureId: string | null;
  escalationLevel: number;
  /** Display names, as the server knows them now; null for nobody, and for an unknown or deleted user. */
  acknowledgedByName?: string | null;
  ownerUserName?: string | null;
  ownerGroupName?: string | null;
  /** The reader holds the right to acknowledge it (ALM §7.3). */
  mayAcknowledge: boolean;
  /** The alarm left the subscriber's filter (closed, or no longer matching). */
  removed: boolean;
}

function args(value: unknown): Record<string, string> {
  if (value instanceof Map) {
    return Object.fromEntries([...value.entries()].map(([k, v]) => [String(k), String(v)]));
  }
  if (value !== null && typeof value === 'object') {
    return Object.fromEntries(Object.entries(value).map(([k, v]) => [k, String(v)]));
  }
  return {};
}

/** Decodes a live item: the positional MessagePack array of `AlarmDto` (keys 0…25). */
export function decodeAlarm(raw: Raw): AlarmItem {
  return {
    id: text(raw[0]),
    ruleId: text(raw[1]),
    ruleKey: text(raw[2]),
    device: maybeText(raw[3]),
    state: text(raw[4]) as AlarmState,
    priority: num(raw[5]),
    band: text(raw[6]),
    titleKey: text(raw[7]),
    titleArgs: args(raw[8]),
    raisedAt: time(raw[9]),
    lastOccurrenceAt: time(raw[10]),
    count: num(raw[11]),
    conditionActive: raw[12] === true,
    acknowledgedAt: maybeTime(raw[13]),
    acknowledgedBy: maybeText(raw[14]),
    ownerUser: maybeText(raw[15]),
    ownerGroup: maybeText(raw[16]),
    shelvedUntil: maybeTime(raw[17]),
    procedureId: maybeText(raw[18]),
    escalationLevel: num(raw[19]),
    removed: raw[20] === true,
    acknowledgedByName: maybeText(raw[22]),
    ownerUserName: maybeText(raw[23]),
    ownerGroupName: maybeText(raw[24]),
    mayAcknowledge: raw[25] === true,
  };
}

/** Not acknowledged yet (ALM §8 counters): `active` or `activeResolved`. */
export function isUnacknowledged(alarm: Pick<AlarmItem, 'state'>): boolean {
  return alarm.state === 'active' || alarm.state === 'activeResolved';
}

/** Default console order (UIO §7): unacknowledged first, then priority (1 first), then newest raised first. */
export function compareAlarms(a: AlarmItem, b: AlarmItem): number {
  const ack = Number(!isUnacknowledged(a)) - Number(!isUnacknowledged(b));
  if (ack !== 0) {
    return ack;
  }
  if (a.priority !== b.priority) {
    return a.priority - b.priority;
  }
  return a.raisedAt < b.raisedAt ? 1 : a.raisedAt > b.raisedAt ? -1 : 0;
}

/** Console filters (UIO §7); everything here goes to the `alarms` subscription (`AlarmFilter`, ALM §8). */
export interface AlarmFilters {
  minPriority?: number;
  maxPriority?: number;
  states?: AlarmState[];
  locationsSubtree?: string[];
  categories?: string[];
  mine?: boolean;
  unassigned?: boolean;
}

/** The subscription filter: only the fields that are set. */
export function alarmLiveFilter(filters: AlarmFilters): Record<string, unknown> {
  const out: Record<string, unknown> = {};
  for (const [name, value] of Object.entries(filters) as [keyof AlarmFilters, unknown][]) {
    if (value === undefined || value === false || (Array.isArray(value) && value.length === 0)) {
      continue;
    }
    out[name] = value;
  }
  return out;
}

/** A counter of the counters bar; clicking it narrows the list (client-side, on top of the subscription). */
export type QuickFilter = { kind: 'unacknowledged' } | { kind: 'mine' } | { kind: 'band'; band: string };

export function matchesQuick(alarm: AlarmItem, quick: QuickFilter | undefined, me: string | undefined): boolean {
  if (quick === undefined) {
    return true;
  }
  switch (quick.kind) {
    case 'unacknowledged':
      return isUnacknowledged(alarm);
    case 'mine':
      return me !== undefined && alarm.ownerUser === me;
    case 'band':
      return alarm.band === quick.band;
  }
}

export interface AlarmCounts {
  active: number;
  unacknowledged: number;
  mine: number;
  byBand: Record<string, number>;
}

/** Counters bar values (UIO §7, same definitions as `GET /alarms/counters`). */
export function countAlarms(alarms: Iterable<AlarmItem>, me: string | undefined): AlarmCounts {
  const counts: AlarmCounts = { active: 0, unacknowledged: 0, mine: 0, byBand: {} };
  for (const alarm of alarms) {
    if (alarm.state === 'closed') {
      continue;
    }
    counts.active += 1;
    if (isUnacknowledged(alarm)) {
      counts.unacknowledged += 1;
    }
    if (me !== undefined && alarm.ownerUser === me) {
      counts.mine += 1;
    }
    counts.byBand[alarm.band] = (counts.byBand[alarm.band] ?? 0) + 1;
  }
  return counts;
}

/** The most urgent unacknowledged alarm ("acknowledge next most urgent", key `A`). */
export function nextMostUrgent(sorted: readonly AlarmItem[]): AlarmItem | undefined {
  return sorted.find(isUnacknowledged);
}

/** A saved console filter (UIO §7 presets), per user in the platform storage. */
export interface AlarmPreset {
  name: string;
  filters: AlarmFilters;
}

/** An alarm of `GET /history/alarms` (HIS §7.1). */
export interface HistoryAlarm {
  id: string;
  raisedAt: string;
  ruleId: string;
  ruleKey: string;
  /** The name of the rule today; null once the rule is deleted. */
  ruleName: LocalizedName | null;
  device: string | null;
  sourceName: string | null;
  state: AlarmState;
  priority: number;
  band: string;
  count: number;
  lastOccurrenceAt: string;
  acknowledgedAt: string | null;
  acknowledgedBy: string | null;
  acknowledgedByName: string | null;
  resolvedAt: string | null;
  closedAt: string | null;
  escalationLevel: number;
}

/** A past alarm as the details show it. History keeps no title: it is the name of the rule. */
export function pastAlarm(alarm: HistoryAlarm, culture: string): AlarmItem {
  return {
    id: alarm.id,
    ruleId: alarm.ruleId,
    ruleKey: alarm.ruleKey,
    device: alarm.device,
    state: alarm.state,
    priority: alarm.priority,
    band: alarm.band,
    titleKey: 'alarms.title',
    titleArgs: { name: pastTitle(alarm, culture) },
    raisedAt: alarm.raisedAt,
    lastOccurrenceAt: alarm.lastOccurrenceAt,
    count: alarm.count,
    conditionActive: false,
    acknowledgedAt: alarm.acknowledgedAt,
    acknowledgedBy: alarm.acknowledgedBy,
    ownerUser: null,
    ownerGroup: null,
    shelvedUntil: null,
    procedureId: null,
    escalationLevel: alarm.escalationLevel,
    acknowledgedByName: alarm.acknowledgedByName,
    ownerUserName: null,
    ownerGroupName: null,
    // A closed alarm of the history.
    mayAcknowledge: false,
    removed: false,
  };
}

export const pastTitle = (alarm: Pick<HistoryAlarm, 'ruleName' | 'ruleKey'>, culture: string): string =>
  alarm.ruleName === null ? alarm.ruleKey : localize(alarm.ruleName, culture);
