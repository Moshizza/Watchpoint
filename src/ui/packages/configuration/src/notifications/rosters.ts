import type { ApiClient } from '@watchpoint/api-client';
import { ifMatch } from '../shared/configApi.ts';
import type { ConfigObjectType } from '../shared/objectTypes.ts';
import { notificationsRoot } from './channels.ts';
import type { Recipient } from './recipients.tsx';

export const weekdays = ['monday', 'tuesday', 'wednesday', 'thursday', 'friday', 'saturday', 'sunday'] as const;
export type Weekday = (typeof weekdays)[number];

/** A weekly shift; an end that is not after the start is on the next day (NOT §10). */
export interface RosterShift {
  days?: Weekday[] | null;
  start: string;
  end: string;
}

export interface RosterEntry {
  order: number;
  calendar?: string | null;
  ranges?: RosterShift[] | null;
  from?: string | null;
  to?: string | null;
  recipients?: Recipient[] | null;
}

export interface RosterRecord {
  id: string;
  version: number;
  name: string;
  timeZone?: string | null;
  entries: RosterEntry[];
  fallback: Recipient[];
}

export interface DutyPerson {
  kind: string;
  id?: string | null;
  /** None for somebody who gets no messages any more. */
  name?: string | null;
  reachable: boolean;
}

export interface OnDuty {
  onDuty: DutyPerson[];
  fallback: DutyPerson[];
  usesFallback: boolean;
}

export interface DutySpan {
  from: string;
  to: string;
  onDuty: DutyPerson[];
  usesFallback: boolean;
}

export interface DutyPlan {
  timeZone: string;
  fallback: DutyPerson[];
  days: { date: string; spans: DutySpan[] }[];
}

const root = '/api/v1/rosters';
export const rostersPath = `${notificationsRoot}/rosters`;

export function rostersApi(api: ApiClient) {
  return {
    list: async () => (await api.send<{ items: RosterRecord[] }>('GET', root)).body.items,
    onDuty: async (id: string) => (await api.send<OnDuty>('GET', `${root}/${id}/on-duty`)).body,
    plan: async (id: string, from: string, to: string) =>
      (await api.send<DutyPlan>('GET', `${root}/${id}/plan?from=${from}&to=${to}`)).body,
  };
}

const custom = { 'x-wp-ui': { custom: true } } as const;

export const rosterObjectType: ConfigObjectType = {
  type: 'notifications.roster',
  labelKey: 'config.notifications.roster',
  route: (id) => `${rostersPath}/${id}`,
  read: async (api, id) => {
    const { name, timeZone, entries, fallback, version } = (await api.send<RosterRecord>('GET', `${root}/${id}`)).body;
    return { content: { name, ...(timeZone == null ? {} : { timeZone }), entries, fallback }, version };
  },
  quickEdit: (api, id, content, version) =>
    api.send('PUT', `${root}/${id}`, { body: content, headers: ifMatch(version) }),
  schema: {
    type: 'object',
    required: ['name', 'fallback'],
    properties: {
      name: { type: 'string', minLength: 1, maxLength: 200, ...custom },
      timeZone: { type: 'string', ...custom },
      entries: { type: 'array', maxItems: 500, ...custom },
      fallback: { type: 'array', minItems: 1, maxItems: 50, ...custom },
    },
  },
  label: (content) => (typeof content?.['name'] === 'string' ? content['name'] : undefined),
};

/** Days are `YYYY-MM-DD`, without a time zone: the service counts them in the zone of the roster. */
export function addDays(day: string, count: number): string {
  const date = new Date(`${day}T00:00:00Z`);
  date.setUTCDate(date.getUTCDate() + count);
  return date.toISOString().slice(0, 10);
}

/** Monday = 0. */
const weekdayIndex = (day: string) => (new Date(`${day}T00:00:00Z`).getUTCDay() + 6) % 7;

export const weekdayOf = (day: string): Weekday => weekdays[weekdayIndex(day)] ?? 'monday';

export const todayIn = (timeZone: string) => new Intl.DateTimeFormat('en-CA', { timeZone }).format(new Date());

/** The first day of the week in a culture, Monday = 0; Monday where the browser does not know. */
export function firstWeekday(culture: string): number {
  const locale = new Intl.Locale(culture) as Intl.Locale & {
    getWeekInfo?(): { firstDay: number };
    weekInfo?: { firstDay: number };
  };
  return ((locale.getWeekInfo?.() ?? locale.weekInfo)?.firstDay ?? 1) - 1;
}

export type PlanView = 'week' | 'month';

/** The days to show for a week or month, in whole weeks. */
export function planRange(view: PlanView, day: string, firstDay: number): { from: string; to: string } {
  const weekOf = (d: string) => addDays(d, -((weekdayIndex(d) - firstDay + 7) % 7));
  if (view === 'week') {
    return { from: weekOf(day), to: addDays(weekOf(day), 6) };
  }
  const first = `${day.slice(0, 7)}-01`;
  const last = addDays(movePlan('month', first, 1), -1);
  return { from: weekOf(first), to: addDays(weekOf(last), 6) };
}

/** A day in the week or month before or after. */
export function movePlan(view: PlanView, day: string, direction: 1 | -1): string {
  if (view === 'week') {
    return addDays(day, 7 * direction);
  }
  const date = new Date(`${day.slice(0, 7)}-01T00:00:00Z`);
  date.setUTCMonth(date.getUTCMonth() + direction);
  return date.toISOString().slice(0, 10);
}

/**
 * Somebody else on duty on a day (NOT §10, swap): an entry with that date before all others, with the shifts that begin on
 * that day. Without a shift, it holds for the whole day.
 */
export function swapEntry(entries: readonly RosterEntry[], day: string): RosterEntry {
  const shifts = new Map<string, RosterShift>();
  for (const shift of entries.flatMap((entry) =>
    entry.from == null && entry.to == null ? (entry.ranges ?? []) : [],
  )) {
    if (shift.days?.includes(weekdayOf(day))) {
      // The dates say on which days; so it stays right when they are made longer.
      shifts.set(`${shift.start}-${shift.end}`, { days: [...weekdays], start: shift.start, end: shift.end });
    }
  }
  return {
    order: Math.min(1, ...entries.map((entry) => entry.order)) - 1,
    from: day,
    to: day,
    recipients: [],
    ...(shifts.size === 0 ? {} : { ranges: [...shifts.values()] }),
  };
}
