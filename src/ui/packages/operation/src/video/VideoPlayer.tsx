import { useCulture, useT } from '@watchpoint/i18n';
import { useEffect, useLayoutEffect, useRef, useState, type ReactNode, type RefObject } from 'react';
import { useOperation } from '../app/context.tsx';
import { secondaryButtonClass } from '../auth/styles.ts';
import { useErrorText } from '../shared/errors.ts';
import { isTransient } from '../shared/keptQuery.ts';
import { useLocked } from '../shared/locked.ts';
import { useSiteTimeZone } from '../shared/siteTime.ts';
import { requestAddress } from './api.ts';
import type { StreamProfile } from './profile.ts';
import type { Head, Take } from './recording.ts';
import { usePausedRight } from './useCameraStream.ts';
import { stillMs } from './connection.ts';
import { createPlayer, type Player, type PlayerState } from './player.ts';

/** Calls back when the element comes into view or goes out of it, with the page or by itself. */
export function watchSeen(element: Element, onSeen: (seen: boolean) => void): () => void {
  let inView = false;
  const tell = () => {
    onSeen(inView && document.visibilityState === 'visible');
  };
  const observer = new IntersectionObserver((entries) => {
    inView = entries.at(-1)?.isIntersecting ?? false;
    tell();
  });
  observer.observe(element);
  document.addEventListener('visibilitychange', tell);
  return () => {
    observer.disconnect();
    document.removeEventListener('visibilitychange', tell);
  };
}

/** The time of the picture of a recording, as far as the client can know it: what was asked for, and how long it plays. */
export function useHeadTime(head: Head): number {
  const [shown, setShown] = useState({ head, at: head.at() });
  useEffect(() => {
    const timer = setInterval(() => {
      setShown({ head, at: head.at() });
    }, 500);
    return () => {
      clearInterval(timer);
    };
  }, [head]);
  return shown.head === head ? shown.at : head.at();
}

function RecordingTime(props: { take: Take }) {
  const t = useT('app');
  const { culture } = useCulture();
  const timeZone = useSiteTimeZone();
  const time = new Intl.DateTimeFormat(culture, { dateStyle: 'short', timeStyle: 'medium', timeZone }).format(
    useHeadTime(props.take.head),
  );
  return t(props.take.paused ? 'video.pausedAt' : 'video.recordingAt', { time });
}

/** The picture that was shown when the person paused: the stream ends, so nobody watches on, and only this one stays. */
function PausedPicture(props: {
  from: RefObject<HTMLVideoElement | null>;
  camera: string;
  head: Head;
  transform: string;
}) {
  const { from, camera, head } = props;
  const [at] = useState(() => Math.floor(head.at()));
  const errorText = useErrorText();
  // No stream tells that the right to it is gone. It is a right to a camera and a time, so the service is asked for this one: now, and
  // again when the rights of the person change (`RefetchOnRightsChange`).
  const right = usePausedRight(camera, at);
  const canvas = useRef<HTMLCanvasElement>(null);
  // Before the player lets go of the stream and empties the element.
  useLayoutEffect(() => {
    if (canvas.current !== null && from.current !== null && from.current.videoWidth > 0) {
      canvas.current.width = from.current.videoWidth;
      canvas.current.height = from.current.videoHeight;
      canvas.current.getContext('2d')?.drawImage(from.current, 0, 0);
    }
  }, [from]);
  if (right.error !== null && !isTransient(right.error)) {
    return (
      <div
        role="alert"
        className="pointer-events-none absolute inset-0 flex items-center justify-center bg-black p-4 text-center text-sm text-white"
      >
        {errorText(right.error).title}
      </div>
    );
  }
  return (
    <canvas
      ref={canvas}
      aria-hidden="true"
      data-testid="paused-picture"
      className="absolute inset-0 h-full w-full object-contain"
      style={{ transform: props.transform, transformOrigin: '0 0' }}
    />
  );
}

/** The video of a camera, live or from a recording (spec VID §8). What is shown ends with the element: the tile is closed, the person signs out. */
export function VideoPlayer(props: {
  cameraId: string;
  cameraName: string;
  /** Another one is another stream. The system of the camera chooses when it is absent. */
  profile?: StreamProfile;
  /** A recording instead of live. */
  recording?: Take | undefined;
  /** Fills the tile around it instead of having a form of its own. */
  fill?: boolean;
  /** Digital zoom, as a CSS transform. */
  transform?: string;
  /** Over the picture, under the texts. */
  children?: ReactNode;
  /** Told how it goes, each time that changes. */
  onState?(state: PlayerState): void;
}) {
  const { cameraId, profile = 'auto', recording } = props;
  const head = recording?.head;
  const paused = recording?.paused === true;
  // The size of the tile is nothing to a recording.
  const stream = head === undefined ? profile : undefined;
  const locked = useLocked();
  const t = useT('app');
  const errorText = useErrorText();
  const { api, platform } = useOperation();
  const video = useRef<HTMLVideoElement>(null);
  const player = useRef<Player>(undefined);
  const [state, setState] = useState<PlayerState>({ kind: 'idle' });
  const tell = useRef(props.onState);
  useEffect(() => {
    tell.current = props.onState;
  });
  useEffect(() => {
    tell.current?.(state);
  }, [state]);

  useEffect(() => {
    const element = video.current;
    if (element === null || locked || paused) {
      return undefined;
    }
    const mine = createPlayer({
      video: element,
      requestStream: () => {
        const { baseUrl } = platform.serverProfile();
        const path = `/api/v1/video/cameras/${cameraId}`;
        if (head === undefined) {
          return requestAddress(api, baseUrl, `${path}/live`, { profile: stream });
        }
        head.ask();
        const what = { start: new Date(head.at()).toISOString(), speed: head.speed };
        return requestAddress(api, baseUrl, `${path}/playback`, what);
      },
      onState: (next) => {
        if (next.kind === 'playing') {
          head?.run();
        } else {
          head?.hold();
          if (next.kind === 'waiting' && next.trouble.kind === 'text' && next.trouble.key === 'still') {
            head?.back(stillMs);
          }
        }
        setState(next);
      },
    });
    player.current = mine;
    const unwatch = watchSeen(element, (seen) => {
      mine.setSeen(seen);
    });
    return () => {
      unwatch();
      mine.dispose();
      head?.hold();
      player.current = undefined;
      setState({ kind: 'idle' });
    };
  }, [api, platform, cameraId, stream, head, locked, paused]);

  const trouble = state.kind === 'waiting' || state.kind === 'ended' ? state.trouble : undefined;
  const why =
    trouble === undefined
      ? undefined
      : trouble.kind === 'text'
        ? t(`video.causes.${trouble.key}`)
        : errorText(trouble.error).title;

  return (
    <figure
      className={`relative w-full overflow-hidden bg-black ${props.fill === true ? 'h-full' : 'aspect-video rounded-md'}`}
      data-player={paused ? 'paused' : state.kind}
      data-profile={head === undefined ? profile : 'recording'}
    >
      <video
        ref={video}
        muted
        playsInline
        disablePictureInPicture
        disableRemotePlayback
        aria-label={t(head === undefined ? 'video.live' : 'video.recorded', { camera: props.cameraName })}
        className="h-full w-full object-contain"
        style={{ transform: props.transform ?? 'none', transformOrigin: '0 0' }}
      />
      {paused && !locked && (
        <PausedPicture
          key={cameraId}
          from={video}
          camera={cameraId}
          head={recording.head}
          transform={props.transform ?? 'none'}
        />
      )}
      {props.children}
      {state.kind === 'playing' || paused ? (
        <figcaption className="pointer-events-none absolute bottom-2 start-2 rounded bg-black/60 px-2 py-0.5 text-xs text-white">
          {recording !== undefined ? (
            <RecordingTime take={recording} />
          ) : (
            state.kind === 'playing' && t(`video.transport.${state.transport}`)
          )}
        </figcaption>
      ) : (
        <div
          role={state.kind === 'ended' ? 'alert' : 'status'}
          className="pointer-events-none absolute inset-0 flex flex-col items-center justify-center gap-2 p-4 text-center text-sm text-white"
        >
          {why !== undefined && <p>{why}</p>}
          {state.kind === 'connecting' && <p>{t('video.connecting')}</p>}
          {state.kind === 'waiting' && <p>{t('video.waiting')}</p>}
          {state.kind === 'ended' && (
            <button
              type="button"
              className={`pointer-events-auto ${secondaryButtonClass}`}
              onClick={() => {
                player.current?.retry();
              }}
            >
              {t('video.retry')}
            </button>
          )}
        </div>
      )}
    </figure>
  );
}
