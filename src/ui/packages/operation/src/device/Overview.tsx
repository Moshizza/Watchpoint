import { useCulture, useT } from '@watchpoint/i18n';
import { formatWpValue, unitSymbol, type PropertyState, type WpValue } from '@watchpoint/model';
import { useDeviceState } from '@watchpoint/live';
import { ErrorView, PropertyValue } from '@watchpoint/ui';
import { useErrorText } from '../shared/errors.ts';
import { splitPropertyPath, useTypesText } from '../shared/names.ts';
import { useDevice, useDeviceRestState } from '../shared/queries.ts';
import { useSiteTime, useSiteTimeZone } from '../shared/siteTime.ts';
import { StaleNote } from '../shared/StaleNote.tsx';
import { useLiveStale } from '../shell/useLiveStatus.ts';

/** `measurement.value` takes its unit from the device attribute `unit` (SCM §6.1, e.g. `Cel` → °C). */
const measurementUnit = (unit: WpValue | undefined) =>
  unit?.k === 'str' && unit.v !== '' ? { unit: unitSymbol(unit.v) } : undefined;

/** Overview tab: properties by capability, health, last events (spec UIO §6). */
export function Overview(props: { deviceId: string }) {
  const t = useT('app');
  const { culture } = useCulture();
  const when = useSiteTime();
  const timeZone = useSiteTimeZone();
  const text = useTypesText();
  const state = useDeviceState(props.deviceId);
  const rest = useDeviceRestState(props.deviceId);
  const device = useDevice(props.deviceId);
  // Not current while the live connection is lost, nor when the device itself could not be read again.
  const liveStale = useLiveStale();
  const outdated = liveStale || device.outdated;
  const errorText = useErrorText();
  if (state === undefined) {
    return <p className="text-wp-text-muted">{t('device.noState')}</p>;
  }

  const groups = new Map<string, [string, PropertyState][]>();
  for (const [path, property] of Object.entries(state.properties)) {
    const { capabilityId } = splitPropertyPath(path);
    if (capabilityId === 'health') {
      // It has its own section below, from the health of the state.
      continue;
    }
    groups.set(capabilityId, [...(groups.get(capabilityId) ?? []), [path, property]]);
  }
  const events = Object.entries(rest.data?.lastEvents ?? {}).sort(([, a], [, b]) => b.time.localeCompare(a.time));
  const fault = (code: string) => text(`capabilities.health.properties.faults.values.${code}`, code);
  const connectivity = text(
    `capabilities.health.properties.connectivity.values.${state.health.connectivity}`,
    state.health.connectivity,
  );

  return (
    <div className="flex flex-col gap-6">
      {[...groups].map(([capabilityId, properties]) => (
        <section key={capabilityId} aria-label={text(`capabilities.${capabilityId}.name`, capabilityId)}>
          <h3 className="mb-1 font-semibold">{text(`capabilities.${capabilityId}.name`, capabilityId)}</h3>
          <dl className="grid grid-cols-[minmax(10rem,1fr)_2fr_auto] gap-x-4 gap-y-1 text-sm">
            {properties.map(([path, property]) => {
              const { propertyId } = splitPropertyPath(path);
              const label = text(`capabilities.${capabilityId}.properties.${propertyId}.name`, propertyId);
              const quality = outdated ? 'stale' : state.effectiveQuality(path);
              const formatted =
                property.value === null
                  ? '—'
                  : formatWpValue(
                      property.value,
                      path === 'measurement.value' ? measurementUnit(device.data?.attributes['unit']) : undefined,
                      culture,
                      {
                        enumLabel: (code) =>
                          text(`capabilities.${capabilityId}.properties.${propertyId}.values.${code}`, code),
                      },
                    );
              return (
                <div key={path} className="contents" data-testid={`property-${path}`} data-quality={quality}>
                  <dt>{label}</dt>
                  <dd>
                    <PropertyValue
                      value={formatted}
                      isStale={quality === 'stale'}
                      timeZone={timeZone}
                      {...(property.lastSeen ? { lastSeen: property.lastSeen } : {})}
                    />
                    {(quality === 'uncertain' || quality === 'bad') && (
                      <span className="ms-2 text-xs text-wp-state-warning" data-testid="quality-marker">
                        {t(`device.quality.${quality}`)}
                      </span>
                    )}
                  </dd>
                  <dd className="text-xs text-wp-text-muted" title={when(property.receivedTime)}>
                    {when(property.sourceTime ?? property.receivedTime)}
                  </dd>
                </div>
              );
            })}
          </dl>
        </section>
      ))}

      <section aria-label={t('device.health.title')}>
        <h3 className="mb-1 font-semibold">{t('device.health.title')}</h3>
        <dl className="grid grid-cols-[minmax(10rem,1fr)_3fr] gap-x-4 gap-y-1 text-sm">
          <dt>{t('device.health.connectivity')}</dt>
          <dd>{connectivity}</dd>
          <dt>{t('device.health.faults')}</dt>
          <dd>
            {state.health.faults.length === 0 ? (
              t('device.health.noFaults')
            ) : (
              <ul>
                {state.health.faults.map((code) => (
                  <li key={code}>{fault(code)}</li>
                ))}
              </ul>
            )}
          </dd>
          <dt>{t('device.health.lastContact')}</dt>
          <dd>{when(state.health.lastContact)}</dd>
        </dl>
      </section>

      <section aria-label={t('device.events.title')}>
        <h3 className="mb-1 font-semibold">{t('device.events.title')}</h3>
        {(liveStale || rest.outdated) && events.length > 0 ? <StaleNote /> : null}
        {rest.error !== null ? (
          <ErrorView
            title={errorText(rest.error).title}
            {...(rest.error.traceId ? { traceId: rest.error.traceId } : {})}
          />
        ) : events.length === 0 ? (
          <p className="text-sm text-wp-text-muted">{t('device.events.none')}</p>
        ) : (
          <ul className="text-sm">
            {events.map(([name, event]) => {
              const { capabilityId, propertyId } = splitPropertyPath(name);
              return (
                <li key={name} data-severity={event.severity}>
                  {text(`capabilities.${capabilityId}.events.${propertyId}.name`, name)} — {when(event.time)}
                </li>
              );
            })}
          </ul>
        )}
      </section>
    </div>
  );
}
