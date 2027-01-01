import { useCulture, useT } from '@watchpoint/i18n';
import { isRecord, pick, str, type Text } from '@watchpoint/operation/synoptics';
import { Button, Field, IconButton, Message, Select, TextInput } from '@watchpoint/ui';
import { Plus, Trash2 } from 'lucide-react';
import { useState } from 'react';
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
      <legend className="mb-1 font-semibold">{t('config.synoptics.draw.line.title')}</legend>
      {series.map((line, i) => (
        <div key={`${line.device} ${line.property}`} className="flex items-center gap-2">
          <TextInput
            size="sm"
            className="min-w-0 flex-1"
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
          <IconButton
            size="sm"
            variant="quiet"
            label={t('config.synoptics.draw.line.remove', { name: titleOf(line) })}
            onClick={() => {
              onChange(series.filter((other) => other !== line));
            }}
          >
            <Trash2 aria-hidden="true" />
          </IconButton>
        </div>
      ))}
      <DeviceField value={device} onChange={setDevice} />
      <Field label={t('config.synoptics.rules.property')}>
        <Select
          size="sm"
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
        </Select>
      </Field>
      {bound.error === undefined ? null : <Message tone="error">{t('config.synoptics.draw.typeNotRead')}</Message>}
      {device !== undefined && bound.ready && offered.length === 0 ? (
        <p role="status">{t('config.synoptics.draw.noProperty.trend')}</p>
      ) : null}
      <Button
        size="sm"
        className="self-start"
        icon={<Plus aria-hidden="true" />}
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
      </Button>
    </fieldset>
  );
}
