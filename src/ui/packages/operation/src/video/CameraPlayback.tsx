import { useState } from 'react';
import { operationPermissions, usePermissions } from '../permissions/permissions.ts';
import { PlaybackBar, ReplayButtons } from './PlaybackBar.tsx';
import { replay, type Take } from './recording.ts';
import { useCapabilities, useSpeeds } from './useCameraStream.ts';
import { VideoPlayer } from './VideoPlayer.tsx';

/** One camera, live or from its recordings (spec VID §8). */
export function CameraPlayback(props: { camera: string; cameraName: string }) {
  const { camera, cameraName } = props;
  const [take, setTake] = useState<Take>();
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
        can?.playback === true &&
        codes.includes(operationPermissions.videoPlayback) && (
          <div className="flex gap-2">
            <ReplayButtons
              onReplay={(ms) => {
                setTake(replay(undefined, ms));
              }}
            />
          </div>
        )
      )}
    </div>
  );
}
