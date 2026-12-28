import type { ApiClient } from '@watchpoint/api-client';
import { useT } from '@watchpoint/i18n';
import { useEffect, useRef, useState } from 'react';
import { useOperation } from '../app/context.tsx';
import { secondaryButtonClass } from '../auth/styles.ts';
import { useErrorText } from '../shared/errors.ts';
import { createPlayer, type Player, type PlayerState } from './player.ts';

/** Asks for a ticket. The answer goes to the connection only: not into a cache, a state or a log. */
async function requestLive(api: ApiClient, baseUrl: string, camera: string): Promise<string> {
  const { wsUrl } = (await api.request('POST', `/api/v1/video/cameras/${camera}/live`, {
    body: { profile: 'auto' },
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
export function VideoPlayer(props: { cameraId: string; cameraName: string }) {
  const { cameraId } = props;
  const t = useT('app');
  const errorText = useErrorText();
  const { api, platform } = useOperation();
  const video = useRef<HTMLVideoElement>(null);
  const player = useRef<Player>(undefined);
  const [state, setState] = useState<PlayerState>({ kind: 'idle' });

  useEffect(() => {
    const element = video.current;
    if (element === null) {
      return undefined;
    }
    const mine = createPlayer({
      video: element,
      requestStream: () => requestLive(api, platform.serverProfile().baseUrl, cameraId),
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
    };
  }, [api, platform, cameraId]);

  const trouble = state.kind === 'waiting' || state.kind === 'ended' ? state.trouble : undefined;
  const why =
    trouble === undefined
      ? undefined
      : trouble.kind === 'text'
        ? t(`video.causes.${trouble.key}`)
        : errorText(trouble.error).title;

  return (
    <figure className="relative aspect-video w-full overflow-hidden rounded-md bg-black" data-player={state.kind}>
      <video
        ref={video}
        muted
        playsInline
        disablePictureInPicture
        disableRemotePlayback
        aria-label={t('video.live', { camera: props.cameraName })}
        className="h-full w-full object-contain"
      />
      {state.kind === 'playing' ? (
        <figcaption className="absolute start-2 top-2 rounded bg-black/60 px-2 py-0.5 text-xs text-white">
          {t(`video.transport.${state.transport}`)}
        </figcaption>
      ) : (
        <div
          role={state.kind === 'ended' ? 'alert' : 'status'}
          className="absolute inset-0 flex flex-col items-center justify-center gap-2 p-4 text-center text-sm text-white"
        >
          {why !== undefined && <p>{why}</p>}
          {state.kind === 'connecting' && <p>{t('video.connecting')}</p>}
          {state.kind === 'waiting' && <p>{t('video.waiting')}</p>}
          {state.kind === 'ended' && (
            <button
              type="button"
              className={secondaryButtonClass}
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
