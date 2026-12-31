import { formatDuration, useCulture, useT } from '@watchpoint/i18n';
import { use } from 'react';
import { cn } from '../utils.ts';
import { FieldContext, TextInput } from './Field.tsx';

export interface DurationInputProps {
  value: string;
  onChange: (iso: string) => void;
  className?: string;
}

function parseIso(iso: string) {
  const regex = /P(?:([0-9]+)D)?(?:T(?:([0-9]+)H)?(?:([0-9]+)M)?(?:([0-9]+)S)?)?/;
  const matches = regex.exec(iso || 'PT0S') ?? [];
  return {
    days: parseInt(matches[1] ?? '0', 10),
    hours: parseInt(matches[2] ?? '0', 10),
    minutes: parseInt(matches[3] ?? '0', 10),
    seconds: parseInt(matches[4] ?? '0', 10),
  };
}

export function DurationInput({ value, onChange, className }: DurationInputProps) {
  const { culture } = useCulture();
  const t = useT('app');

  const field = use(FieldContext);
  const names = new Intl.DisplayNames(culture, { type: 'dateTimeField' });

  const { days, hours, minutes, seconds } = parseIso(value);

  const update = (d: number, h: number, min: number, s: number) => {
    let iso = 'P';
    if (d > 0) iso += `${d}D`;
    if (h > 0 || min > 0 || s > 0 || d === 0) {
      iso += 'T';
      if (h > 0) iso += `${h}H`;
      if (min > 0) iso += `${min}M`;
      if (s > 0 || (h === 0 && min === 0 && d === 0)) iso += `${s}S`;
    }
    onChange(iso);
  };

  return (
    <div
      role="group"
      aria-labelledby={field?.labelId}
      aria-describedby={field?.describedBy}
      data-testid="duration-input"
      className={cn('flex flex-col gap-1', className)}
    >
      <FieldContext value={undefined}>
        <div className="flex flex-wrap items-center gap-2">
          <TextInput
            type="number"
            min="0"
            id={field?.id}
            aria-label={names.of('hour')}
            data-testid="duration-hours"
            value={hours}
            onChange={(e) => {
              const h = Math.max(0, parseInt(e.target.value || '0', 10));
              update(days, h, minutes, seconds);
            }}
            after={<span className="pe-1.5">{t('form.hoursUnit')}</span>}
            className="max-w-26"
          />

          <TextInput
            type="number"
            min="0"
            max="59"
            aria-label={names.of('minute')}
            data-testid="duration-minutes"
            value={minutes}
            onChange={(e) => {
              const min = Math.max(0, parseInt(e.target.value || '0', 10));
              update(days, hours, min, seconds);
            }}
            after={<span className="pe-1.5">{t('form.minutesUnit')}</span>}
            className="max-w-26"
          />

          <TextInput
            type="number"
            min="0"
            max="59"
            aria-label={names.of('second')}
            data-testid="duration-seconds"
            value={seconds}
            onChange={(e) => {
              const s = Math.max(0, parseInt(e.target.value || '0', 10));
              update(days, hours, minutes, s);
            }}
            after={<span className="pe-1.5">{t('form.secondsUnit')}</span>}
            className="max-w-26"
          />
        </div>
      </FieldContext>

      <span data-testid="duration-formatted" className="text-xs text-wp-text-muted">
        {formatDuration(value, culture)}
      </span>
    </div>
  );
}
