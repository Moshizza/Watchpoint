import { useCulture, useT } from '@watchpoint/i18n';
import { deviceTitle } from '../shared/names.ts';
import { useDevice, useDeviceLinks, type DeviceLink } from '../shared/queries.ts';
import { TabLink } from '../shell/TabLink.tsx';

function Linked(props: { id: string }) {
  const { culture } = useCulture();
  const device = useDevice(props.id);
  return (
    <TabLink to={`/devices/${props.id}`} className="text-wp-accent hover:underline">
      {device.data === undefined ? props.id : deviceTitle(device.data, culture)}
    </TabLink>
  );
}

/** Links tab: linked devices grouped by link kind (spec UIO §6). */
export function Links(props: { deviceId: string }) {
  const t = useT('app');
  const links = useDeviceLinks(props.deviceId);
  const byKind = new Map<string, DeviceLink[]>();
  for (const link of links.data?.items ?? []) {
    byKind.set(link.kind, [...(byKind.get(link.kind) ?? []), link]);
  }
  if (byKind.size === 0) {
    return <p className="text-sm text-wp-text-muted">{t('device.links.none')}</p>;
  }
  return (
    <div className="flex flex-col gap-4">
      {[...byKind].map(([kind, items]) => (
        <section key={kind} aria-label={kind}>
          <h3 className="mb-1 font-semibold">{kind}</h3>
          <ul className="text-sm">
            {items.map((link) => (
              <li key={link.id}>
                <Linked id={link.fromId === props.deviceId ? link.toId : link.fromId} />
              </li>
            ))}
          </ul>
        </section>
      ))}
    </div>
  );
}
