import { useT } from '@watchpoint/i18n';
import { DevicePick } from '../alarms/ScopeBuilder.tsx';

/** The one device an element is for, found by its name; another one takes its place. */
export function DeviceField(props: { value: string | undefined; onChange(device: string | undefined): void }) {
  const t = useT('app');
  return (
    <DevicePick
      label={t('config.synoptics.types.device')}
      value={props.value === undefined ? [] : [props.value]}
      onChange={(ids) => {
        props.onChange(ids.at(-1));
      }}
    />
  );
}
