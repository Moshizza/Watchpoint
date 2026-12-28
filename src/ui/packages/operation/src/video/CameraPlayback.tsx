import { useT } from '@watchpoint/i18n';
import { useRef, useState } from 'react';
import { secondaryButtonClass } from '../auth/styles.ts';
import { operationPermissions, usePermissions } from '../permissions/permissions.ts';
import { PlaybackBar, ReplayButtons } from './PlaybackBar.tsx';
import { PtzControls, type Hand } from './PtzControls.tsx';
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
  const root = useRef<HTMLDivElement>(null);
  const handRef = useRef<Hand>(null);
  const [wanted, setWanted] = useState(false);
  const { ptz = [] } = can ?? {};
  const movable = take === undefined && ptz.length > 0 && codes.includes(operationPermissions.videoPtz);
  const moving = wanted && movable;
  return (
    <div className="flex flex-col gap-2">
      {/* It takes keys while the camera is moved; each has a button as well. */}
      {/* eslint-disable-next-line jsx-a11y/no-noninteractive-element-interactions */}
      <div
        ref={root}
        role="group"
        aria-label={cameraName}
        // eslint-disable-next-line jsx-a11y/no-noninteractive-tabindex
        tabIndex={moving ? 0 : -1}
        className="relative focus:outline-none focus-visible:ring-2 focus-visible:ring-wp-accent"
        onKeyDown={(event) => {
          if (event.key === 'Escape' && moving) {
            setWanted(false);
          }
        }}
      >
        <VideoPlayer cameraId={camera} cameraName={cameraName} recording={take} />
        {moving && (
          <PtzControls
            camera={camera}
            cameraName={cameraName}
            can={ptz}
            root={root}
            handRef={handRef}
            onClose={() => {
              setWanted(false);
            }}
          />
        )}
      </div>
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
                setWanted(false);
                setTake(replay(undefined, ms));
              }}
            />
          )}
          {movable && (
            <button
              type="button"
              aria-pressed={moving}
              className={secondaryButtonClass}
              onClick={() => {
                setWanted(!moving);
                root.current?.focus();
              }}
            >
              {t('video.ptz.move')}
            </button>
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
