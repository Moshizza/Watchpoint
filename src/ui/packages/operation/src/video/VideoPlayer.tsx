import type { ApiClient } from '@watchpoint/api-client';
import { useT } from '@watchpoint/i18n';
import { useEffect, useRef, useState, type ReactNode } from 'react';
import { useOperation } from '../app/context.tsx';
import { secondaryButtonClass } from '../auth/styles.ts';
import { useErrorText } from '../shared/errors.ts';
import { useLocked } from '../shared/locked.ts';
import type { StreamProfile } from './profile.ts';
import { createPlayer, type Player, type PlayerState } from './player.ts';

/** Asks for a ticket. The answer goes to the connection only: not into a cache, a state or a log. */
async function requestLive(api: ApiClient, baseUrl: string, camera: string, profile: string): Promise<string> {
  const { wsUrl } = (await api.request('POST', `/api/v1/video/cameras/${camera}/live`, {
    body: { profile },
  })) as { wsUrl: string };
  const address = new URL(wsUrl, baseUrl);
  address.protocol = address.protocol === 'https:' ? 'wss:' : 'ws:';
  return address.href;
}

/** Calls back when the element comes into view or goes out of it, with the page or by itself. */
function watchSeen(element: Element, onSeen: (seen: boolean) => void): () => void {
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

/** The live video of a camera (spec VID §8). What is shown ends with the element: the tile is closed, the person signs out. */
export function VideoPlayer(props: {
  cameraId: string;
  cameraName: string;
  /** Another one is another stream. The system of the camera chooses when it is absent. */
  profile?: StreamProfile;
  /** Fills the tile around it instead of having a form of its own. */
  fill?: boolean;
  /** Digital zoom, as a CSS transform. */
  transform?: string;
  /** Over the picture, under the texts. */
  children?: ReactNode;
}) {
  const { cameraId, profile = 'auto' } = props;
  const locked = useLocked();
  const t = useT('app');
  const errorText = useErrorText();
  const { api, platform } = useOperation();
  const video = useRef<HTMLVideoElement>(null);
  const player = useRef<Player>(undefined);
  const [state, setState] = useState<PlayerState>({ kind: 'idle' });

  useEffect(() => {
    const element = video.current;
    if (element === null || locked) {
      return undefined;
    }
    const mine = createPlayer({
      video: element,
      requestStream: () => requestLive(api, platform.serverProfile().baseUrl, cameraId, profile),
      onState: setState,
    });
    player.current = mine;
    const unwatch = watchSeen(element, (seen) => {
      mine.setSeen(seen);
    });
    return () => {
      unwatch();
      mine.dispose();
      player.current = undefined;
      setState({ kind: 'idle' });
    };
  }, [api, platform, cameraId, profile, locked]);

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
      data-player={state.kind}
      data-profile={profile}
    >
      <video
        ref={video}
        muted
        playsInline
        disablePictureInPicture
        disableRemotePlayback
        aria-label={t('video.live', { camera: props.cameraName })}
        className="h-full w-full object-contain"
        style={{ transform: props.transform ?? 'none', transformOrigin: '0 0' }}
      />
      {props.children}
      {state.kind === 'playing' ? (
        <figcaption className="pointer-events-none absolute bottom-2 start-2 rounded bg-black/60 px-2 py-0.5 text-xs text-white">
          {t(`video.transport.${state.transport}`)}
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
