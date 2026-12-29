import { locationPathNames } from '@watchpoint/model';
import { DateTimeInput } from '@watchpoint/ui';
import { useId, useMemo, useState } from 'react';
import { usePermissions } from '../permissions/permissions.ts';
import { deviceTitle } from '../shared/names.ts';
import { useDeviceList, useDeviceNames, useLocations } from '../shared/queries.ts';
import { useCalendarNames, usePeopleNames, usePeopleSearch } from './hooks.ts';
import {
  plainRanges,
  readRange,
  writeRange,
  type Parameters,
  type RangeChoice,
  type RangeForm,
  type ReportParameter,
  type ReportTemplate,
} from './model.ts';
import { input } from './parts.tsx';
import { reportPermissions } from './permissions.ts';
import { PickMany } from './PickMany.tsx';
import { useReportText } from './text.ts';

/** The most locations or persons of one parameter (RPT §4). */
const maxItems = 200;
/** The most devices: each is a line of its own in a chart (RPT §5). */
const maxDevices = 8;

/** The calendars to choose; one that is set and gone stays visible. */
export function CalendarSelect(props: { id: string; value: string; onChange: (key: string) => void }) {
  const { t, name } = useReportText();
  const calendars = useCalendarNames().data?.items ?? [];
  const gone = props.value !== '' && !calendars.some((c) => c.key === props.value);
  return (
    <select id={props.id} className={input} value={props.value} onChange={(e) => props.onChange(e.target.value)}>
      <option value="">{t('reportPages.choose')}</option>
      {gone ? <option value={props.value}>{props.value}</option> : null}
      {calendars.map((calendar) => (
        <option key={calendar.key} value={calendar.key}>
          {name(calendar.name)}
        </option>
      ))}
    </select>
  );
}

function RangeField(props: {
  id: string;
  label: string;
  value: unknown;
  required: boolean;
  /** Whether fixed dates can be chosen: not for a schedule, whose reports would all be the same. */
  dates: boolean;
  /** Whether a period of a calendar can be chosen: not in a template (RPT §8.1). */
  calendars: boolean;
  onChange: (value: unknown) => void;
}) {
  const { t, zone } = useReportText();
  // What is typed is kept here: a half-filled range has no value. A value set from outside replaces it.
  const [typed, setForm] = useState<RangeForm>(() => readRange(props.value));
  const form = JSON.stringify(writeRange(typed)) === JSON.stringify(props.value) ? typed : readRange(props.value);
  const set = (patch: Partial<RangeForm>) => {
    const next = { ...form, ...patch };
    if (next.choice === 'dates' && next.from === '') {
      const day = new Date();
      day.setHours(0, 0, 0, 0);
      next.to = day.toISOString();
      day.setDate(day.getDate() - 7);
      next.from = day.toISOString();
    }
    setForm(next);
    props.onChange(writeRange(next));
  };
  const choices: RangeChoice[] = [
    ...(props.required ? [] : ([''] as RangeChoice[])),
    ...plainRanges,
    'previousDays',
    'previousHours',
    ...(props.calendars || form.choice === 'calendar' ? (['calendar'] as const) : []),
    ...(props.dates || form.choice === 'dates' ? (['dates'] as const) : []),
  ];
  return (
    <div className="flex flex-col gap-1">
      <label htmlFor={props.id} className="text-xs">
        {props.label}
      </label>
      <div className="flex flex-wrap items-start gap-2">
        <select
          id={props.id}
          className={input}
          value={form.choice}
          onChange={(e) => set({ choice: e.target.value as RangeChoice })}
        >
          {choices.map((choice) => (
            <option key={choice} value={choice}>
              {t(`reportPages.range.${choice === '' ? 'none' : choice}`)}
            </option>
          ))}
        </select>
        {form.choice === 'previousDays' || form.choice === 'previousHours' ? (
          <input
            type="number"
            min={1}
            max={form.choice === 'previousDays' ? 366 : 8784}
            aria-label={t(`reportPages.range.${form.choice}Count`)}
            className={`${input} w-24`}
            value={Number.isNaN(form.count) ? '' : form.count}
            onChange={(e) => set({ count: e.target.valueAsNumber })}
          />
        ) : null}
        {form.choice === 'calendar' ? (
          <>
            <label htmlFor={`${props.id}-calendar`} className="sr-only">
              {t('reportPages.calendar')}
            </label>
            <CalendarSelect
              id={`${props.id}-calendar`}
              value={form.calendar}
              onChange={(calendar) => set({ calendar })}
            />
          </>
        ) : null}
        {form.choice === 'dates' ? (
          <>
            <fieldset className="flex flex-col">
              <legend className="text-xs">{t('reportPages.range.from')}</legend>
              <DateTimeInput timeZone={zone} value={form.from} onChange={(from) => set({ from: from.toISOString() })} />
            </fieldset>
            <fieldset className="flex flex-col">
              <legend className="text-xs">{t('reportPages.range.to')}</legend>
              <DateTimeInput timeZone={zone} value={form.to} onChange={(to) => set({ to: to.toISOString() })} />
            </fieldset>
          </>
        ) : null}
      </div>
    </div>
  );
}

/** The most matches offered at once. */
const mostFound = 50;

function LocationsField(props: {
  label: string;
  value: readonly string[];
  required: boolean;
  onChange: (ids: string[]) => void;
}) {
  const { t, culture } = useReportText();
  const [text, setText] = useState('');
  const locations = useLocations().data?.items;
  const names = useMemo(
    () => new Map(locations?.map((l) => [l.id, locationPathNames(l, locations, culture).join(' / ')])),
    [locations, culture],
  );
  const path = (id: string) => names.get(id) ?? '';
  const wanted = text.trim().toLowerCase();
  const found = [...names].flatMap(([id, name]) => (name.toLowerCase().includes(wanted) ? [{ id, name }] : []));
  return (
    <PickMany
      label={props.label}
      testId="report-locations"
      chosen={props.value.map((id) => ({ id, name: path(id) || t('reportPages.unknown') }))}
      found={found.slice(0, mostFound)}
      more={found.length > mostFound}
      text={text}
      onText={setText}
      onAdd={(id) => props.onChange([...props.value, id])}
      onRemove={(id) => props.onChange(props.value.filter((v) => v !== id))}
      max={maxItems}
      {...(props.required ? {} : { none: t('reportPages.allLocations') })}
    />
  );
}

interface PickFieldProps {
  label: string;
  value: readonly string[];
  required: boolean;
  onChange: (ids: string[] | undefined) => void;
}

function DevicesField(props: PickFieldProps) {
  const { t, culture } = useReportText();
  const [text, setText] = useState('');
  const nameOf = useDeviceNames(props.value);
  const found = useDeviceList(text.trim() === '' ? {} : { text: text.trim() }, 20).data?.pages[0];
  return (
    <PickMany
      label={props.label}
      testId="report-devices"
      chosen={props.value.map((id) => ({ id, name: nameOf(id) ?? t('reportPages.unknown') }))}
      more={found?.nextCursor != null}
      found={(found?.items ?? []).map((device) => ({ id: device.id, name: deviceTitle(device, culture) }))}
      text={text}
      onText={setText}
      onAdd={(id) => props.onChange([...props.value, id])}
      onRemove={(id) => {
        const left = props.value.filter((v) => v !== id);
        props.onChange(left.length === 0 ? undefined : left);
      }}
      max={maxDevices}
    />
  );
}

/** Users or groups by name, for who may see reports about the work of persons. */
function PeopleField(props: PickFieldProps & { kind: 'users' | 'userGroups' }) {
  const { t } = useReportText();
  const [text, setText] = useState('');
  const allowed = usePermissions().has(reportPermissions.operators);
  const names = new Map(usePeopleNames(props.kind, props.value, allowed).data?.items.map((p) => [p.id, p.name]));
  const found = usePeopleSearch(props.kind, text, allowed).data;
  if (!allowed) {
    return (
      <p className="text-sm text-wp-text-muted">
        {props.label}: {t('reportPages.noPeople')}
      </p>
    );
  }
  return (
    <PickMany
      label={props.label}
      testId={`report-${props.kind}`}
      chosen={props.value.map((id) => ({ id, name: names.get(id) ?? t('reportPages.unknown') }))}
      found={found?.items ?? []}
      more={found?.nextCursor != null}
      text={text}
      onText={setText}
      onAdd={(id) => props.onChange([...props.value, id])}
      onRemove={(id) => {
        const left = props.value.filter((v) => v !== id);
        props.onChange(left.length === 0 ? undefined : left);
      }}
      max={maxItems}
      {...(props.required ? {} : { none: t('reportPages.everybody') })}
    />
  );
}

/** One parameter as a field; also a fixed value of the same kind in the template editor. */
export function ParameterField(props: {
  id: string;
  parameter: ReportParameter;
  value: unknown;
  dates: boolean;
  calendars?: boolean;
  onChange: (value: unknown) => void;
}) {
  const { t, name } = useReportText();
  const { id, parameter, value, onChange } = props;
  const required = parameter.required === true;
  const label = name(parameter.label) + (required ? ' *' : '');
  switch (parameter.kind) {
    case 'timeRange':
      return (
        <RangeField
          id={id}
          label={label}
          value={value}
          required={required}
          dates={props.dates}
          calendars={props.calendars !== false}
          onChange={onChange}
        />
      );
    case 'scope':
      return (
        <LocationsField
          label={label}
          value={Array.isArray(value) ? (value as string[]) : []}
          required={required}
          onChange={onChange}
        />
      );
    case 'boolean':
      return (
        <label className="flex items-center gap-2 text-sm">
          <input type="checkbox" checked={value === true} onChange={(e) => onChange(e.target.checked)} />
          {label}
        </label>
      );
    case 'devices':
      return (
        <DevicesField
          label={label}
          value={Array.isArray(value) ? (value as string[]) : []}
          required={required}
          onChange={onChange}
        />
      );
    case 'users':
    case 'userGroups':
      return (
        <PeopleField
          kind={parameter.kind}
          label={label}
          value={Array.isArray(value) ? (value as string[]) : []}
          required={required}
          onChange={onChange}
        />
      );
    default:
      break;
  }
  const number = parameter.kind === 'number' || parameter.kind === 'priority';
  return (
    <div className="flex max-w-xs flex-col gap-1">
      <label htmlFor={id} className="text-xs">
        {label}
      </label>
      {parameter.kind === 'enum' ? (
        <select
          id={id}
          className={input}
          value={typeof value === 'string' ? value : ''}
          onChange={(e) => onChange(e.target.value === '' ? undefined : e.target.value)}
        >
          <option value="">{t('reportPages.choose')}</option>
          {(parameter.options ?? []).map((option) => (
            <option key={option} value={option}>
              {option}
            </option>
          ))}
        </select>
      ) : (
        <input
          id={id}
          type={number ? 'number' : 'text'}
          className={input}
          {...(number ? {} : { maxLength: 200 })}
          {...(parameter.kind === 'priority' ? { min: 1, max: 1000 } : {})}
          value={typeof value === 'string' || typeof value === 'number' ? value : ''}
          onChange={(e) =>
            onChange(e.target.value === '' ? undefined : number ? e.target.valueAsNumber : e.target.value)
          }
        />
      )}
    </div>
  );
}

/** The parameters of a report, one field for each (RPT §8.4). */
export function ParameterForm(props: {
  template: ReportTemplate;
  value: Parameters;
  dates: boolean;
  onChange: (value: Parameters) => void;
}) {
  const base = useId();
  return (
    <div className="flex flex-col gap-3" data-testid="report-parameters">
      {props.template.parameters.map((parameter) => (
        <ParameterField
          key={parameter.name}
          id={`${base}-${parameter.name}`}
          parameter={parameter}
          value={props.value[parameter.name]}
          dates={props.dates}
          onChange={(value) => props.onChange({ ...props.value, [parameter.name]: value })}
        />
      ))}
    </div>
  );
}
