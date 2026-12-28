import { useT } from '@watchpoint/i18n';
import { useState } from 'react';
import { secondaryButtonClass } from '../auth/styles.ts';
import { operationPermissions, usePermissions } from '../permissions/permissions.ts';
import { PlaybackBar, ReplayButtons } from './PlaybackBar.tsx';
import { replay, type Take } from './recording.ts';
import { SnapshotDialog } from './SnapshotDialog.tsx';
import { useCapabilities, useSpeeds } from './useCameraStream.ts';
import { VideoPlayer } from './VideoPlayer.tsx';

/** One camera, live or from its recordings (spec VID §8). */
export function CameraPlayback(props: { camera: string; cameraName: string }) {
  const { camera, cameraName } = props;
  const t = useT('app');
  const [take, setTake] = useState<Take>();
  const [picture, setPicture] = useState(false);
  const { codes } = usePermissions();
  const [can] = useCapabilities([camera]).data;
  const speeds = useSpeeds([camera]);
  return (
    <div className="flex flex-col gap-2">
      <VideoPlayer cameraId={camera} cameraName={cameraName} recording={take} />
      {take !== undefined ? (
        <PlaybackBar
          camera={camera}
          cameraName={cameraName}
          take={take}
          speeds={speeds}
          onTake={setTake}
          onLive={() => {
            setTake(undefined);
          }}
        />
      ) : (
        <div className="flex gap-2">
          {can?.playback === true && codes.includes(operationPermissions.videoPlayback) && (
            <ReplayButtons
              onReplay={(ms) => {
                setTake(replay(undefined, ms));
              }}
            />
          )}
          {can?.snapshot === true && (
            <button
              type="button"
              className={secondaryButtonClass}
              onClick={() => {
                setPicture(true);
              }}
            >
              {t('video.snapshot.button')}
            </button>
          )}
        </div>
      )}
      {picture && (
        <SnapshotDialog
          camera={camera}
          cameraName={cameraName}
          at={undefined}
          onClose={() => {
            setPicture(false);
          }}
        />
      )}
    </div>
  );
}
