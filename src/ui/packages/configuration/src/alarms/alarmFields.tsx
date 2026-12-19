import { useT } from '@watchpoint/i18n';
import { useId, useState, type ReactNode } from 'react';
import { FieldProblems, type EditorParts } from '../forms/ObjectEditor.tsx';
import { fieldIdOf } from '../shared/problems.ts';
import { fieldClass } from '../registry/fields.tsx';

export const durationUnits = ['seconds', 'minutes', 'hours'] as const;
export type DurationUnit = (typeof durationUnits)[number];
const unitSeconds: Record<DurationUnit, number> = { seconds: 1, minutes: 60, hours: 3600 };
const unitLetter: Record<DurationUnit, string> = { seconds: 'S', minutes: 'M', hours: 'H' };

/** Seconds of an ISO 8601 duration of days, hours, minutes and seconds (`PT1H30M`, `P1D`); undefined otherwise. */
export function isoSeconds(iso: string | null | undefined): number | undefined {
  if (iso === null || iso === undefined) {
    return undefined;
  }
  const match = /^P(?:(\d+)D)?(?:T(?:(\d+)H)?(?:(\d+)M)?(?:(\d+(?:\.\d+)?)S)?)?$/.exec(iso);
  if (match === null || iso === 'P' || iso.endsWith('T')) {
    return undefined;
  }
  const [, days, hours, minutes, seconds] = match;
  return Number(days ?? 0) * 86400 + Number(hours ?? 0) * 3600 + Number(minutes ?? 0) * 60 + Number(seconds ?? 0);
}

/** The ISO duration of an amount of a unit (`5`, minutes → `PT5M`). */
export function isoOf(amount: number, unit: DurationUnit): string {
  return `PT${amount}${unitLetter[unit]}`;
}

/** The largest unit that divides a duration exactly, for showing it (`PT90M` → 90 minutes, `PT2H` → 2 hours). */
export function splitDuration(seconds: number): { amount: number; unit: DurationUnit } {
  if (seconds !== 0 && seconds % 3600 === 0) {
    return { amount: seconds / 3600, unit: 'hours' };
  }
  if (seconds !== 0 && seconds % 60 === 0) {
    return { amount: seconds / 60, unit: 'minutes' };
  }
  return { amount: seconds, unit: 'seconds' };
}

/**
 * A duration as an amount and a unit, stored as ISO 8601 (`PT10S`). `maxSeconds` is checked here (the server checks
 * again: `alarms.rule.delay_range`); `optional` durations may be emptied (null).
 */
export function DurationField(props: {
  label: string;
  value: string | null | undefined;
  onChange(value: string | null): void;
  maxSeconds?: number;
  optional?: boolean;
  pointer?: string;
  messages?: readonly string[];
  disabled?: boolean | undefined;
}) {
  const t = useT('app');
  const seconds = isoSeconds(props.value);
  const shown = seconds === undefined ? undefined : splitDuration(seconds);
  const [unit, setUnit] = useState<DurationUnit>(shown?.unit ?? 'seconds');
  const [text, setText] = useState<string | undefined>(undefined);
  const ownId = useId();
  const id = (props.pointer === undefined ? undefined : fieldIdOf(props.pointer)) ?? ownId;
  const amountText =
    text ??
    (shown === undefined ? '' : String(shown.unit === unit ? shown.amount : (seconds ?? 0) / unitSeconds[unit]));
  const parsed = amountText.trim() === '' ? undefined : Number(amountText);
  const invalid = parsed !== undefined && (!Number.isInteger(parsed) || parsed < 0);
  const tooLong =
    parsed !== undefined && props.maxSeconds !== undefined && parsed * unitSeconds[unit] > props.maxSeconds;
  const commit = (amount: string, nextUnit: DurationUnit) => {
    const value = amount.trim() === '' ? undefined : Number(amount);
    if (value === undefined) {
      if (props.optional === true) {
        props.onChange(null);
      }
      return;
    }
    if (Number.isInteger(value) && value >= 0) {
      props.onChange(isoOf(value, nextUnit));
    }
  };
  const messages = [
    ...(invalid ? [t('config.alarms.duration.invalid')] : []),
    ...(tooLong
      ? [
          t('config.alarms.duration.tooLong', {
            max: splitDuration(props.maxSeconds ?? 0).amount,
            unit: t(`config.alarms.duration.units.${splitDuration(props.maxSeconds ?? 0).unit}`),
          }),
        ]
      : []),
    ...(props.messages ?? []),
  ];
  return (
    <div className="flex flex-col gap-1 text-sm">
      <label htmlFor={id} className="font-medium">
        {props.label}
      </label>
      <div className="flex items-center gap-2">
        <input
          id={id}
          type="number"
          min={0}
          step={1}
          className={`${fieldClass} w-24`}
          disabled={props.disabled}
          aria-invalid={messages.length > 0}
          value={amountText}
          onChange={(event) => {
            setText(event.target.value);
            commit(event.target.value, unit);
          }}
          onBlur={() => {
            setText(undefined);
          }}
        />
        <select
          aria-label={t('config.alarms.duration.unit', { field: props.label })}
          className={fieldClass}
          disabled={props.disabled}
          value={unit}
          onChange={(event) => {
            const next = event.target.value as DurationUnit;
            setUnit(next);
            commit(amountText, next);
          }}
        >
          {durationUnits.map((candidate) => (
            <option key={candidate} value={candidate}>
              {t(`config.alarms.duration.units.${candidate}`)}
            </option>
          ))}
        </select>
      </div>
      <FieldProblems messages={messages} id={`${id}-problems`} />
    </div>
  );
}

/** A labelled control of an alarm editor with the problems of its JSON pointer under it. */
export function AlarmField(props: {
  label: string;
  pointer: string;
  parts: EditorParts;
  children(id: string): ReactNode;
}) {
  const id = fieldIdOf(props.pointer) ?? props.pointer;
  return (
    <div className="flex flex-col gap-1 text-sm">
      <label htmlFor={id} className="font-medium">
        {props.label}
      </label>
      {props.children(id)}
      <FieldProblems messages={props.parts.messagesAt(props.pointer)} id={`${id}-problems`} />
    </div>
  );
}

/** A section of an alarm editor with a heading. */
export function EditorSection(props: { title: string; children: ReactNode; testId?: string }) {
  const headingId = useId();
  return (
    <section
      aria-labelledby={headingId}
      className="flex flex-col gap-3 rounded border border-wp-border p-3"
      data-testid={props.testId}
    >
      <h3 id={headingId} className="text-sm font-semibold">
        {props.title}
      </h3>
      {props.children}
    </section>
  );
}
