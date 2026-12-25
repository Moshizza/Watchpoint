import { useCulture, useT } from '@watchpoint/i18n';
import { formatWpValue, localize, type LocalizedName, type WpValue } from '@watchpoint/model';
import { useDevice, useDeviceCustomFields } from '../shared/queries.ts';

/** A localized name stored as an object value (`{ default, translations }`) is shown in the user's language. */
function isLocalizedName(value: unknown): value is LocalizedName {
  return typeof value === 'object' && value !== null && typeof (value as { default?: unknown }).default === 'string';
}

export function formatValue(value: WpValue, culture: string): string {
  if (value.k === 'obj' && isLocalizedName(value.v)) {
    return localize(value.v, culture);
  }
  return formatWpValue(value, undefined, culture);
}

/** Attributes tab: read-only attributes and custom fields, formatted, the custom fields by their name (spec UIO §6). */
export function Attributes(props: { deviceId: string }) {
  const t = useT('app');
  const { culture } = useCulture();
  const device = useDevice(props.deviceId);
  const custom = device.data?.customFields;
  const definitions = useDeviceCustomFields(custom !== undefined && Object.keys(custom).length > 0).data?.items;
  const nameOf = (key: string) => {
    const label = definitions?.find((field) => field.key === key)?.label;
    return label === undefined ? key : localize(label, culture);
  };
  const section = (
    title: string,
    values: Record<string, WpValue> | undefined,
    label: (key: string) => string = (key) => key,
  ) => {
    const entries = Object.entries(values ?? {})
      .map(([key, value]) => [key, label(key), value] as const)
      .sort(([, a], [, b]) => a.localeCompare(b));
    return (
      <section aria-label={title}>
        <h3 className="mb-1 font-semibold">{title}</h3>
        {entries.length === 0 ? (
          <p className="text-sm text-wp-text-muted">{t('device.attributes.none')}</p>
        ) : (
          <dl className="grid grid-cols-[minmax(10rem,1fr)_3fr] gap-x-4 gap-y-1 text-sm">
            {entries.map(([key, name, value]) => (
              <div key={key} className="contents">
                <dt>{name}</dt>
                <dd>{formatValue(value, culture)}</dd>
              </div>
            ))}
          </dl>
        )}
      </section>
    );
  };
  return (
    <div className="flex flex-col gap-6">
      {section(t('device.attributes.attributes'), device.data?.attributes)}
      {section(t('device.attributes.customFields'), custom, nameOf)}
    </div>
  );
}
