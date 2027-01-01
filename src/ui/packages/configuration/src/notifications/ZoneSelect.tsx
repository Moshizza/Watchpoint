import { useT } from '@watchpoint/i18n';
import { Select } from '@watchpoint/ui';

/** A time zone; none = that of the site. */
export function ZoneSelect(props: { value: string; onChange(zone: string | undefined): void }) {
  const t = useT('app');
  const { value, onChange } = props;
  const zones = Intl.supportedValuesOf('timeZone');
  return (
    <Select
      size="sm"
      value={value}
      onChange={(event) => {
        onChange(event.target.value === '' ? undefined : event.target.value);
      }}
    >
      <option value="">{t('config.notifications.rosters.siteTimeZone')}</option>
      {(value === '' || zones.includes(value) ? zones : [value, ...zones]).map((name) => (
        <option key={name} value={name}>
          {name}
        </option>
      ))}
    </Select>
  );
}
