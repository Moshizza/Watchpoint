import { useParams } from 'react-router';
import { DeviceList } from './DeviceList.tsx';

/** `/explore`, `/explore/locations/:id`, `/explore/servers/:id`: the device list of the selected scope. */
export function ExplorerPage(props: { scope?: 'location' | 'server' }) {
  const { id } = useParams();
  const scope = props.scope !== undefined && id !== undefined ? { [props.scope]: id } : {};
  return <DeviceList scope={scope} key={`${props.scope ?? 'all'}-${id ?? ''}`} />;
}
