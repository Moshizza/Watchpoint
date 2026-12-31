import type { LocalizedName } from '@watchpoint/model';

export type ParameterKind =
  | 'timeRange'
  | 'scope'
  | 'users'
  | 'userGroups'
  | 'priority'
  | 'text'
  | 'number'
  | 'boolean'
  | 'enum'
  | 'devices'
  /** Only an argument of a data source; the template editor offers the properties. */
  | 'property';

/** What the user chooses when a report runs (RPT §4). */
export interface ReportParameter {
  name: string;
  kind: ParameterKind;
  label: LocalizedName;
  default?: unknown;
  required?: boolean;
  options?: string[] | null;
}

export interface ReportTemplate {
  id: string | null;
  key: string;
  name: LocalizedName;
  description: LocalizedName | null;
  parameters: ReportParameter[];
  standard: boolean;
}

export type ReportFormat = 'html' | 'xlsx' | 'csv' | 'pdf';

export interface FormatInfo {
  format: ReportFormat;
  available: boolean;
  reason?: string | null;
}

export interface ReportOutput {
  format: ReportFormat;
  fileId: string;
  name: string;
  size: number;
}

export type RunStatus = 'queued' | 'running' | 'succeeded' | 'failed';

export interface ReportRun {
  id: string;
  template: string;
  reader: string;
  status: RunStatus;
  queuedAt: string;
  finishedAt: string | null;
  errorCode?: string | null;
  outputs: ReportOutput[];
  schedule?: string | null;
  scheduledAt?: string | null;
}

export type ScheduleTrigger =
  { type: 'cron'; expression: string } | { type: 'calendar'; calendar: string; edge: 'start' | 'end' };

/** The fields of a schedule that its form changes. */
export interface ScheduleFields {
  name: string;
  template: string;
  parameters: Parameters;
  trigger: ScheduleTrigger;
  formats: ReportFormat[];
  timeZone?: string;
  culture?: string | null;
  recipients?: string[];
  contacts?: string[];
  attach?: boolean;
  /** The folder of the node the report of the owner is written to. */
  export?: ScheduleExport | null;
  enabled: boolean;
}

export interface ScheduleExport {
  folder: string;
  pattern: string;
}

/** A folder schedules can write to (RPT §8.4). */
export interface ExportFolder {
  name: string;
  problemCode?: string | null;
}

export interface ReportSchedule extends ScheduleFields {
  id: string;
  owner: string;
  timeZone: string;
  recipients: string[];
  contacts: string[];
  attach: boolean;
  nextRunAt?: string | null;
  lastRunAt?: string | null;
  problemCode?: string | null;
  version: number;
}

export interface Recipient {
  kind: 'user' | 'contact';
  id: string;
  name: string;
  hasEmail?: boolean | null;
}

export interface CalendarName {
  key: string;
  name: LocalizedName;
}

export type Parameters = Record<string, unknown>;

/** The relative ranges without an argument (RPT §8.1). */
export const plainRanges = [
  'today',
  'yesterday',
  'previousWeek',
  'previousMonth',
  'previousQuarter',
  'previousYear',
  'monthToDate',
] as const;

export type RangeChoice = (typeof plainRanges)[number] | 'previousDays' | 'previousHours' | 'calendar' | 'dates' | '';

/** A time range as the form shows it. */
export interface RangeForm {
  choice: RangeChoice;
  count: number;
  calendar: string;
  from: string;
  to: string;
}

/** Reads the value of a time range parameter. */
export function readRange(value: unknown): RangeForm {
  const form: RangeForm = { choice: '', count: 7, calendar: '', from: '', to: '' };
  if (typeof value !== 'object' || value === null) {
    return form;
  }
  const { relative, from, to } = value as { relative?: unknown; from?: unknown; to?: unknown };
  if (typeof from === 'string' && typeof to === 'string') {
    return { ...form, choice: 'dates', from, to };
  }
  if (typeof relative !== 'string') {
    return form;
  }
  const at = relative.indexOf(':');
  const kind = at < 0 ? relative : relative.slice(0, at);
  const argument = at < 0 ? '' : relative.slice(at + 1);
  if (kind === 'previousCalendarPeriod') {
    return { ...form, choice: 'calendar', calendar: argument };
  }
  return { ...form, choice: kind as RangeChoice, count: argument === '' ? form.count : Number(argument) };
}

/** The value the server takes, or undefined while something is missing. */
export function writeRange(form: RangeForm): unknown {
  switch (form.choice) {
    case '':
      return undefined;
    case 'dates':
      return form.from !== '' && form.to !== '' && form.from < form.to ? { from: form.from, to: form.to } : undefined;
    case 'calendar':
      return form.calendar === '' ? undefined : { relative: `previousCalendarPeriod:${form.calendar}` };
    case 'previousDays':
    case 'previousHours':
      return Number.isInteger(form.count) && form.count >= 1 ? { relative: `${form.choice}:${form.count}` } : undefined;
    default:
      return { relative: form.choice };
  }
}

/** The parameters of a report with their defaults. */
export function defaultsOf(template: ReportTemplate): Parameters {
  return Object.fromEntries(
    template.parameters.flatMap((p) => (p.default === undefined || p.default === null ? [] : [[p.name, p.default]])),
  );
}

const absent = (value: unknown) =>
  value === undefined || value === null || value === '' || (Array.isArray(value) && value.length === 0);

/** What is sent: nothing for what is not set. */
export function givenParameters(parameters: Parameters): Parameters {
  return Object.fromEntries(Object.entries(parameters).filter(([, value]) => !absent(value)));
}

/** The required parameters without a value. */
export function missingParameters(template: ReportTemplate, parameters: Parameters): string[] {
  return template.parameters.filter((p) => p.required === true && absent(parameters[p.name])).map((p) => p.name);
}

/** When a schedule makes its report, as the form shows it. */
export interface TriggerForm {
  kind: 'daily' | 'weekly' | 'monthly' | 'calendar' | 'cron';
  /** `HH:mm`. */
  time: string;
  /** 0 is Sunday, as in the expression. */
  days: number[];
  day: number;
  calendar: string;
  edge: 'start' | 'end';
  expression: string;
}

const pad = (n: string) => n.padStart(2, '0');

/** Reads a trigger; an expression that is none of the simple ones stays as it is. */
export function readTrigger(trigger: ScheduleTrigger | undefined): TriggerForm {
  const form: TriggerForm = {
    kind: 'daily',
    time: '06:00',
    days: [1],
    day: 1,
    calendar: '',
    edge: 'end',
    expression: '',
  };
  if (trigger === undefined) {
    return form;
  }
  if (trigger.type === 'calendar') {
    return { ...form, kind: 'calendar', calendar: trigger.calendar, edge: trigger.edge };
  }
  const { expression } = trigger;
  const simple = /^(\d{1,2}) (\d{1,2}) (\*|\d{1,2}) \* (\*|[0-6](?:,[0-6])*)$/.exec(expression);
  if (simple === null) {
    return { ...form, kind: 'cron', expression };
  }
  const [, minute = '0', hour = '0', day = '*', days = '*'] = simple;
  const time = `${pad(hour)}:${pad(minute)}`;
  if (day === '*' && days === '*') {
    return { ...form, time, expression };
  }
  if (day === '*') {
    return { ...form, kind: 'weekly', time, days: days.split(',').map(Number), expression };
  }
  return days === '*'
    ? { ...form, kind: 'monthly', time, day: Number(day), expression }
    : { ...form, kind: 'cron', expression };
}

/** The trigger the server takes, or undefined while something is missing. */
export function writeTrigger(form: TriggerForm): ScheduleTrigger | undefined {
  if (form.kind === 'calendar') {
    return form.calendar === '' ? undefined : { type: 'calendar', calendar: form.calendar, edge: form.edge };
  }
  if (form.kind === 'cron') {
    return form.expression.trim() === '' ? undefined : { type: 'cron', expression: form.expression.trim() };
  }
  const at = /^(\d{2}):(\d{2})/.exec(form.time);
  if (at === null || (form.kind === 'weekly' && form.days.length === 0)) {
    return undefined;
  }
  const start = `${Number(at[2])} ${Number(at[1])}`;
  const days = [...form.days].sort((a, b) => a - b).join(',');
  const rest = form.kind === 'daily' ? '* * *' : form.kind === 'weekly' ? `* * ${days}` : `${form.day} * *`;
  return { type: 'cron', expression: `${start} ${rest}` };
}
