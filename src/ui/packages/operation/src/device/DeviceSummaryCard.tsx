import { useCulture, useT } from '@watchpoint/i18n';
import { useDeviceState } from '@watchpoint/live';
import { buttonStyle, StateBadge } from '@watchpoint/ui';
import { DeviceActions } from '../app/DeviceActions.tsx';
import { DeviceContext } from '../app/DeviceContext.tsx';
import { deviceTitle, useTypeName } from '../shared/names.ts';
import { useDevice } from '../shared/queries.ts';
import { StaleNote } from '../shared/StaleNote.tsx';
import { toBadgeState } from '../shared/states.ts';
import { TabLink } from '../shell/TabLink.tsx';
import { useLiveStale } from '../shell/useLiveStatus.ts';

/** Compact summary of the selected device, shown in the context panel (spec UIO §6). */
export function DeviceSummaryCard(props: { id: string }) {
  const t = useT('app');
  const { culture } = useCulture();
  const typeName = useTypeName();
  const device = useDevice(props.id);
  const state = useDeviceState(props.id);
  const liveStale = useLiveStale();
  if (device.data === undefined) {
    return null;
  }
  return (
    <section aria-label={t('device.summary')} className="flex flex-col gap-3 p-4 text-sm">
      <header>
        <h2 className="text-lg font-bold">{deviceTitle(device.data, culture)}</h2>
        <p className="text-wp-text-muted">{typeName(device.data.type.id)}</p>
      </header>
      {liveStale || device.outdated ? <StaleNote /> : null}
      <StateBadge state={toBadgeState(state?.overall)} />
      <DeviceContext deviceId={props.id} />
      <TabLink to={`/devices/${props.id}`} className={buttonStyle({ className: 'self-start' })}>
        {t('device.open')}
      </TabLink>
      <DeviceActions deviceId={props.id} />
    </section>
  );
}
