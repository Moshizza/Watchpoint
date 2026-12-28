import { useT } from '@watchpoint/i18n';
import { DevicePick } from '../alarms/ScopeBuilder.tsx';

/** The one device an element is for, found by its name; another one takes its place. One that is there stays, whatever it is. */
export function DeviceField(props: {
  value: string | undefined;
  /** Only cameras are offered. */
  camera?: boolean;
  onChange(device: string | undefined): void;
}) {
  const t = useT('app');
  return (
    <DevicePick
      label={t(props.camera === true ? 'config.synoptics.draw.camera' : 'config.synoptics.types.device')}
      {...(props.camera === true ? { capability: 'video' } : {})}
      value={props.value === undefined ? [] : [props.value]}
      onChange={(ids) => {
        props.onChange(ids.at(-1));
      }}
    />
  );
}
