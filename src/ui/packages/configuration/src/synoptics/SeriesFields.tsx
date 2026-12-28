import { useCulture, useT } from '@watchpoint/i18n';
import { isRecord, pick, str, type Text } from '@watchpoint/operation/synoptics';
import { useState } from 'react';
import { fieldClass } from '../registry/fields.tsx';
import { buttonClass } from '../shared/Dialog.tsx';
import { DeviceField } from './DeviceField.tsx';
import { written } from './LanguageFields.tsx';
import { usePropertyText } from './RuleDialog.tsx';
import { useBoundDevice, useDevice } from './useBoundDevice.ts';

/** A line of a chart as the plan has it; what else is written of it stays. */
export interface Line {
  readonly device: string;
  readonly property: string;
  readonly label?: Text;
}
/** The most a plan may have (`schemas/synoptic.schema.json`). */
const most = 20;

export const linesOf = (value: unknown): readonly Line[] =>
  (Array.isArray(value) ? value : []).filter(
    (one): one is Line => isRecord(one) && str(one['device' as never]) !== undefined,
  );

/** The lines of a chart: recorded numbers of devices, each with a name. */
export function SeriesFields(props: { series: readonly Line[]; onChange(series: readonly Line[]): void }) {
  const t = useT('app');
  const { culture } = useCulture();
  const language = culture.split('-')[0] ?? 'en';
  const nameOf = usePropertyText();
  const { series, onChange } = props;
  const [device, setDevice] = useState<string>();
  const [chosen, setChosen] = useState('');
  const bound = useBoundDevice(device);
  const own = useDevice(device);
  const offered = [...bound.properties].flatMap(([path, info]) =>
    ['integer', 'decimal'].includes(info.valueType) && !bound.unrecorded.has(path) ? [path] : [],
  );
  const property = offered.includes(chosen) ? chosen : '';
  const isThere = series.some((line) => line.device === device && line.property === property);
  const titleOf = (line: Line) => pick(line.label, culture) || nameOf(line.property);
  return (
    <fieldset className="flex flex-col gap-2">
      <legend className="mb-1 font-medium">{t('config.synoptics.draw.line.title')}</legend>
      {series.map((line, i) => (
        <div key={`${line.device} ${line.property}`} className="flex items-center gap-2">
          <input
            className={`${fieldClass} min-w-0 flex-1`}
            dir="auto"
            aria-label={t('config.synoptics.draw.line.name', { number: i + 1 })}
            value={line.label?.[language] ?? pick(line.label, culture)}
            onChange={(event) => {
              onChange(
                series.map((other) =>
                  other === line ? { ...line, label: { ...line.label, [language]: event.target.value } } : other,
                ),
              );
            }}
          />
          <span className="text-wp-text-muted">{nameOf(line.property)}</span>
          <button
            type="button"
            className={buttonClass}
            aria-label={t('config.synoptics.draw.line.remove', { name: titleOf(line) })}
            onClick={() => {
              onChange(series.filter((other) => other !== line));
            }}
          >
            <span aria-hidden>×</span>
          </button>
        </div>
      ))}
      <DeviceField value={device} onChange={setDevice} />
      <label className="flex flex-col gap-1">
        {t('config.synoptics.rules.property')}
        <select
          className={fieldClass}
          value={property}
          disabled={device === undefined || !bound.ready}
          onChange={(event) => {
            setChosen(event.target.value);
          }}
        >
          <option value="">{t('config.synoptics.draw.choose')}</option>
          {offered.map((path) => (
            <option key={path} value={path}>
              {nameOf(path)}
            </option>
          ))}
        </select>
      </label>
      {bound.error === undefined ? null : <p role="alert">{t('config.synoptics.draw.typeNotRead')}</p>}
      {device !== undefined && bound.ready && offered.length === 0 ? (
        <p role="status">{t('config.synoptics.draw.noProperty.trend')}</p>
      ) : null}
      <button
        type="button"
        className={`${buttonClass} self-start`}
        disabled={device === undefined || property === '' || isThere || own.data === undefined || series.length >= most}
        onClick={() => {
          if (device !== undefined && own.data !== undefined) {
            // By the name of the device: two of one kind are told apart.
            const label = written({ [language]: own.data.displayName });
            onChange([...series, { device, property, label }]);
            setDevice(undefined);
          }
        }}
      >
        {t('config.synoptics.draw.line.add')}
      </button>
    </fieldset>
  );
}
