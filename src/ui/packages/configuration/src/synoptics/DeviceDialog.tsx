import { useQuery } from '@tanstack/react-query';
import { useT } from '@watchpoint/i18n';
import { num, str } from '@watchpoint/operation/synoptics';
import { useState } from 'react';
import { useRegistryApi } from '../registry/queries.ts';
import { AddDialog, type AddProps } from './AddDialog.tsx';
import { tidy } from './commands.ts';
import { DeviceField } from './DeviceField.tsx';
import type { NewElement } from './drawing.ts';

/**
 * Asks for the device of a symbol or of a camera view. A view is drawn as it is written in the plan (spec SYN §4.1), so what
 * the registry knows of the camera is written into it here: its angle, and its direction and range when that is asked for.
 */
export function DeviceDialog(props: AddProps & { metersPerUnit: number | undefined }) {
  const t = useT('app');
  const registry = useRegistryApi();
  const { element, disabled, changing, onAdd, onClose, metersPerUnit } = props;
  const [device, setDevice] = useState(str(element.device));
  const [asKnown, setAsKnown] = useState(false);
  const view = element.type === 'cameraCone';
  const found = useQuery({
    queryKey: ['config', 'synoptics', 'geometry', device],
    enabled: view && device !== undefined,
    queryFn: () => registry.device(device ?? ''),
  });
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
    onAdd({ ...element, device, ...(view ? angle : {}), ...(asKnown && isKnown ? direction : {}) } as NewElement);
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
      <DeviceField value={device} onChange={setDevice} />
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
