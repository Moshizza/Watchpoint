import { useQuery } from '@tanstack/react-query';
import { useCulture, useT } from '@watchpoint/i18n';
import { useRef, useState } from 'react';
import type { Moment } from '../app/extensions.ts';
import { secondaryButtonClass } from '../auth/styles.ts';
import { operationPermissions, usePermissions } from '../permissions/permissions.ts';
import { useErrorText } from '../shared/errors.ts';
import { deviceTitle } from '../shared/names.ts';
import { useDeviceReads } from '../shared/queries.ts';
import { useTabs } from '../shell/tabs.tsx';
import { useCamerasOf } from './cameras.ts';
import { takeFrom, type Take } from './recording.ts';
import { useCameraStream } from './useCameraStream.ts';
import { VideoPlayer } from './VideoPlayer.tsx';

/** What led to the alarm is seen too. */
const beforeMs = 10_000;
/** So many play by themselves: each is a stream of the person. */
const atOnce = 4;

function LinkedCamera(props: { camera: string; name: string; moment: Moment | undefined; mayPlayBack: boolean }) {
  const { camera, moment } = props;
  const t = useT('app');
  const picture = useRef<HTMLDivElement>(null);
  const { profile, playback } = useCameraStream(camera, picture);
  const [recording, setRecording] = useState<Take>();
  const recorded = recording !== undefined;
  return (
    <li className="flex flex-col gap-1">
      <span className="truncate text-xs text-wp-text-muted">{props.name}</span>
      <div ref={picture} className="aspect-video w-full overflow-hidden rounded-md bg-black">
        {profile === undefined ? null : (
          <VideoPlayer cameraId={camera} cameraName={props.name} profile={profile} recording={recording} fill />
        )}
      </div>
      {moment !== undefined && playback && props.mayPlayBack && (
        <button
          type="button"
          className={`self-start ${secondaryButtonClass}`}
          aria-label={t(recorded ? 'video.linked.liveOf' : 'video.linked.fromOf', { camera: props.name })}
          onClick={() => {
            setRecording(recorded ? undefined : takeFrom(Date.parse(moment.at) - beforeMs));
          }}
        >
          {t(recorded ? 'video.linked.live' : 'video.linked.from')}
        </button>
      )}
    </li>
  );
}

function Cameras({
  deviceId,
  moment,
  mayPlayBack,
}: {
  deviceId: string;
  moment: Moment | undefined;
  mayPlayBack: boolean;
}) {
  const t = useT('app');
  const { culture } = useCulture();
  const errorText = useErrorText();
  const camerasOf = useCamerasOf();
  const { currentPath } = useTabs();
  const [all, setAll] = useState(false);
  const { data: cameras = [], error } = useQuery({
    queryKey: ['video.cameras', deviceId],
    queryFn: () => camerasOf(deviceId),
    staleTime: 60_000,
  });
  const names = useDeviceReads(cameras);
  if (error !== null) {
    return <p role="status">{t('video.linked.error', { reason: errorText(error).title })}</p>;
  }
  // The page of a camera has a tab for it: not twice beside each other.
  const onItsPage =
    moment === undefined && cameras[0] === deviceId && currentPath.split('?')[0] === `/devices/${deviceId}`;
  if (cameras.length === 0 || onItsPage) {
    return null;
  }
  return (
    <section aria-label={t('video.linked.title')} data-testid="linked-video" className="flex flex-col gap-2 text-sm">
      <ul className="grid grid-cols-[repeat(auto-fit,minmax(14rem,1fr))] gap-2">
        {cameras.slice(0, all ? undefined : atOnce).map((camera) => {
          const read = names.get(camera)?.data;
          return (
            <LinkedCamera
              key={camera}
              camera={camera}
              name={read ? deviceTitle(read, culture) : t('video.wall.unknown')}
              moment={moment}
              mayPlayBack={mayPlayBack}
            />
          );
        })}
      </ul>
      {!all && cameras.length > atOnce && (
        <button
          type="button"
          className={`self-start ${secondaryButtonClass}`}
          onClick={() => {
            setAll(true);
          }}
        >
          {t('video.linked.all', { count: cameras.length })}
        </button>
      )}
    </section>
  );
}

/** The cameras of a device where it is looked at: itself, or those that view it (spec VID §8). */
export function LinkedVideo(props: { deviceId: string; moment?: Moment | undefined }) {
  const { codes } = usePermissions();
  return codes.includes(operationPermissions.videoLive) ? (
    <Cameras
      key={`${props.deviceId} ${props.moment?.at ?? ''}`}
      deviceId={props.deviceId}
      moment={props.moment}
      mayPlayBack={codes.includes(operationPermissions.videoPlayback)}
    />
  ) : null;
}
