import { useT } from '@watchpoint/i18n';
import { str } from '@watchpoint/operation/synoptics';
import { useState } from 'react';
import { fieldClass } from '../registry/fields.tsx';
import { AddDialog, type AddProps } from './AddDialog.tsx';
import { DeviceField } from './DeviceField.tsx';
import type { NewElement } from './drawing.ts';
import { readings, type Reading } from './properties.ts';
import { usePropertyText } from './RuleDialog.tsx';
import { useBoundDevice } from './useBoundDevice.ts';

/** Asks which property of which device an element shows, and how. */
export function DataDialog({ element, disabled, changing, onAdd, onClose }: AddProps) {
  const t = useT('app');
  const name = usePropertyText();
  const before = element as Readonly<Record<string, unknown>>;
  const [as, setAs] = useState<Reading>(() => readings.find((one) => one === element.type) ?? 'value');
  const [device, setDevice] = useState(str(element.device));
  const [chosen, setChosen] = useState(str(before['property']) ?? '');
  const bound = useBoundDevice(device);
  /** Only a number has a place between two ends, and only what is recorded has a trend. */
  const fits = (path: string) =>
    as === 'value' ||
    (['integer', 'decimal'].includes(bound.properties.get(path)?.valueType ?? '') &&
      (as !== 'sparkline' || !bound.unrecorded.has(path)));
  const offered = [...bound.properties.keys()].filter(fits);
  const property = offered.includes(chosen) ? chosen : '';
  const submit = () => {
    const unit = bound.properties.get(property)?.unit ?? undefined;
    const suffix = changing !== true && as === 'value' && unit !== undefined ? { suffix: ` ${unit}` } : {};
    onAdd({ ...element, type: as, device, property, ...suffix } as NewElement);
  };
  return (
    <AddDialog
      title={t(changing === true ? 'config.synoptics.properties.changing' : 'config.synoptics.draw.newData')}
      confirm={changing === true ? t('config.synoptics.apply') : undefined}
      ready={device !== undefined && property !== ''}
      disabled={disabled}
      onClose={onClose}
      onSubmit={submit}
    >
      <DeviceField value={device} onChange={setDevice} />
      <label className="flex flex-col gap-1">
        {t('config.synoptics.draw.shownAs')}
        <select
          className={fieldClass}
          value={as}
          onChange={(event) => {
            setAs(event.target.value as Reading);
          }}
        >
          {readings.map((one) => (
            <option key={one} value={one}>
              {t(`config.synoptics.types.${one}`)}
            </option>
          ))}
        </select>
      </label>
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
              {name(path)}
            </option>
          ))}
        </select>
      </label>
      {bound.error === undefined ? null : <p role="alert">{t('config.synoptics.draw.typeNotRead')}</p>}
      {device !== undefined && bound.ready && offered.length === 0 ? (
        <p role="status">{t(`config.synoptics.draw.noProperty.${as === 'sparkline' ? 'trend' : 'number'}`)}</p>
      ) : null}
    </AddDialog>
  );
}
