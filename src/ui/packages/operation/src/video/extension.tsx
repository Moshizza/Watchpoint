import { Video, Clapperboard } from 'lucide-react';
import { useCulture } from '@watchpoint/i18n';
import type { OperationExtension } from '../app/extensions.ts';
import { operationPermissions } from '../permissions/permissions.ts';
import { deviceTitle } from '../shared/names.ts';
import { useDevice } from '../shared/queries.ts';
import { LinkedVideo } from './LinkedVideo.tsx';
import { CameraPlayback } from './CameraPlayback.tsx';
import { ExportsPage } from './ExportsPage.tsx';
import { VideoWall } from './VideoWall.tsx';

/** The device page "Video" tab of a camera. */
function DeviceVideoTab(props: { deviceId: string }) {
  const { culture } = useCulture();
  const device = useDevice(props.deviceId);
  return (
    <div className="max-w-5xl">
      <CameraPlayback
        key={props.deviceId}
        camera={props.deviceId}
        cameraName={device.data === undefined ? '' : deviceTitle(device.data, culture)}
      />
    </div>
  );
}

/** T6.06: video in the operation UI (spec VID §8). */
export const videoExtension: OperationExtension = {
  id: 'video',
  routes: [
    { path: 'video', element: <VideoWall key="own" /> },
    { path: 'video/exports', element: <ExportsPage /> },
    { path: 'video/:id', element: <VideoWall /> },
  ],
  screens: [
    {
      id: 'video',
      icon: Video,
      labelKey: 'video.title',
      path: '/video',
      permitted: (codes) => codes.includes(operationPermissions.videoLive),
    },
    {
      id: 'videoExports',
      icon: Clapperboard,
      labelKey: 'video.export.list',
      path: '/video/exports',
      permitted: (codes) => codes.includes(operationPermissions.videoExport),
    },
  ],
  tabTitle: (path, t) =>
    path === '/video/exports'
      ? t('video.export.list')
      : path === '/video' || path.startsWith('/video/')
        ? t('video.title')
        : undefined,
  deviceContext: (deviceId, moment) => <LinkedVideo deviceId={deviceId} moment={moment} />,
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
