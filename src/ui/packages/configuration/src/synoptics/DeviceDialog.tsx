import { useT } from '@watchpoint/i18n';
import { useTypesText } from '@watchpoint/operation';
import { num, str } from '@watchpoint/operation/synoptics';
import { useState } from 'react';
import { fieldClass } from '../registry/fields.tsx';
import { AddDialog, type AddProps } from './AddDialog.tsx';
import { tidy } from './commands.ts';
import { DeviceField } from './DeviceField.tsx';
import type { NewElement } from './drawing.ts';
import { useSymbols } from './planApi.ts';
import { useDevice } from './useBoundDevice.ts';

/**
 * Asks for the device of a symbol or of a camera view. A view is drawn as it is written in the plan (spec SYN §4.1), so what
 * the registry knows of the camera is written into it here: its angle, and its direction and range when that is asked for.
 */
export function DeviceDialog(props: AddProps & { metersPerUnit: number | undefined }) {
  const t = useT('app');
  const { element, disabled, changing, onAdd, onClose, metersPerUnit } = props;
  const [device, setDevice] = useState(str(element.device));
  const [asKnown, setAsKnown] = useState(false);
  const view = element.type === 'cameraCone';
  const [symbol, setSymbol] = useState(str((element as Readonly<Record<string, unknown>>)['symbol']) ?? '');
  const library = useSymbols();
  const nameOf = useTypesText();
  const symbols = [...new Set([...(library.data?.types ?? []), ...(symbol === '' ? [] : [symbol])])];
  const found = useDevice(view ? device : undefined);
  const { azimuth, fieldOfView, range } = found.data?.geometry ?? {};
  // Metres mean something only on a plan with a scale.
  const reach = metersPerUnit === undefined || typeof range !== 'number' ? undefined : tidy(range / metersPerUnit);
  const direction = {
    ...(typeof azimuth === 'number' ? { azimuth } : {}),
    ...(reach === undefined ? {} : { range: reach }),
  };
  const isKnown = Object.keys(direction).length > 0;
  const submit = () => {
    const angle = typeof fieldOfView === 'number' && device !== str(element.device) ? { fov: fieldOfView } : {};
    const own = view ? angle : { symbol: symbol === '' ? undefined : symbol };
    onAdd({ ...element, device, ...own, ...(asKnown && isKnown ? direction : {}) } as NewElement);
  };
  return (
    <AddDialog
      title={t(changing === true ? 'config.synoptics.properties.changing' : 'config.synoptics.draw.newCamera')}
      confirm={changing === true ? t('config.synoptics.apply') : undefined}
      // Not before it is known what the registry has; without an answer the view stays as it was drawn.
      ready={device !== undefined && !found.isLoading}
      disabled={disabled}
      onClose={onClose}
      onSubmit={submit}
    >
      <DeviceField camera={view} value={device} onChange={setDevice} />
      {view ? null : (
        <label className="flex flex-col gap-1">
          {t('config.synoptics.symbols.symbol')}
          <select
            className={fieldClass}
            value={symbol}
            onChange={(event) => {
              setSymbol(event.target.value);
            }}
          >
            <option value="">{t('config.synoptics.symbols.ofType')}</option>
            {symbols.map((id) => (
              <option key={id} value={id}>
                {nameOf(`types.${id}.name`, id)}
              </option>
            ))}
          </select>
        </label>
      )}
      {view || !library.isError ? null : <p role="status">{t('config.synoptics.symbols.notRead')}</p>}
      {isKnown ? (
        <label className="flex items-center gap-2">
          <input
            type="checkbox"
            checked={asKnown}
            onChange={(event) => {
              setAsKnown(event.target.checked);
            }}
          />
          {t('config.synoptics.draw.asInRegistry')}
        </label>
      ) : null}
      {isKnown || typeof fieldOfView === 'number' ? <p>{t('config.synoptics.draw.copied')}</p> : null}
      {view && num(range, 0) > 0 && metersPerUnit === undefined ? <p>{t('config.synoptics.draw.noScale')}</p> : null}
    </AddDialog>
  );
}
