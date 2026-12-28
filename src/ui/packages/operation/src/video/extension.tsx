import { useCulture } from '@watchpoint/i18n';
import type { OperationExtension } from '../app/extensions.ts';
import { operationPermissions } from '../permissions/permissions.ts';
import { deviceTitle } from '../shared/names.ts';
import { useDevice } from '../shared/queries.ts';
import { VideoPlayer } from './VideoPlayer.tsx';

/** The device page "Video" tab of a camera. */
function DeviceVideoTab(props: { deviceId: string }) {
  const { culture } = useCulture();
  const device = useDevice(props.deviceId);
  return (
    <div className="max-w-5xl">
      <VideoPlayer
        key={props.deviceId}
        cameraId={props.deviceId}
        cameraName={device.data === undefined ? '' : deviceTitle(device.data, culture)}
      />
    </div>
  );
}

/** T6.06: video in the operation UI (spec VID §8). */
export const videoExtension: OperationExtension = {
  id: 'video',
  deviceTabs: [
    {
      id: 'video',
      labelKey: 'video.title',
      shown: ({ capabilities, codes }) =>
        capabilities.includes('video') && codes.includes(operationPermissions.videoLive),
      render: ({ deviceId }) => <DeviceVideoTab deviceId={deviceId} />,
    },
  ],
};
