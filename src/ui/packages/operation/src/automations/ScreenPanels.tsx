import { useApiClient, useApiQuery } from '@watchpoint/api-client/react';
import { ApiError, type ApiClient } from '@watchpoint/api-client';
import { useCulture, useT } from '@watchpoint/i18n';
import { localize, type LocalizedName } from '@watchpoint/model';
import { X } from 'lucide-react';
import { useCallback, useEffect, useRef, useState } from 'react';
import { useOperation } from '../app/context.tsx';
import { useSiteTimeZone } from '../shared/siteTime.ts';
import { TabLink } from '../shell/TabLink.tsx';
import { usePopups, type Popup } from '../shell/popups.tsx';
import type { StoredPicture } from '../video/api.ts';
import type { PlayerState } from '../video/player.ts';
import { fetchFile } from '../video/saveFile.ts';
import { useCameraStream } from '../video/useCameraStream.ts';
import { VideoPlayer } from '../video/VideoPlayer.tsx';

/** So many panels at once, the newest; an older one comes back when one of them is closed (AUT §7.9). */
export const maxScreenPanels = 3;

/** How long to wait before the node is asked again after a request that failed. */
export const retryMs = 3_000;
/** Nothing is shown for longer than an hour. */
const maxRetries = 3_600_000 / retryMs;

/** What an automation shows this person now (`GET /automation-screens/{run}/{number}`). */
interface Screen {
  automationName: LocalizedName;
  text: string | null;
  /** The cameras this person may see now. */
  cameras: { id: string; name: string }[];
  /** How many others there are. */
  hidden: number;
  at: string;
  until: string;
}

/** The person has no stream left: another tile has to close first. */
const isFull = (state: PlayerState) =>
  state.kind === 'waiting' &&
  state.trouble.kind === 'error' &&
  state.trouble.error instanceof ApiError &&
  state.trouble.error.code === 'video.limit.reached';

/** The picture of now, taken once: it stands there until there is a stream again. */
function StillPicture({ camera, name }: { camera: string; name: string }) {
  const t = useT('app');
  const api = useApiClient() as unknown as Pick<ApiClient, 'request' | 'download'>;
  const [url, setUrl] = useState<string>();
  const asked = useRef(false);
  const here = useRef(false);
  useEffect(() => {
    here.current = true;
    return () => {
      here.current = false;
    };
  }, []);
  useEffect(() => {
    // One for each opening: the service counts them, and the audit has a record of each.
    if (asked.current) {
      return;
    }
    asked.current = true;
    const take = async () => {
      const file = (await api.request('POST', `/api/v1/video/cameras/${camera}/snapshot`)) as StoredPicture;
      const blob = await fetchFile(api, file.id);
      if (here.current) {
        setUrl(URL.createObjectURL(blob));
      }
    };
    // Without a picture the text of the player still says why there is none.
    take().catch(() => undefined);
  }, [api, camera]);
  useEffect(
    () => () => {
      if (url !== undefined) {
        URL.revokeObjectURL(url);
      }
    },
    [url],
  );
  return url === undefined ? null : (
    <img
      src={url}
      alt={t('automations.screen.still', { camera: name })}
      data-testid="screen-still"
      className="absolute inset-0 h-full w-full object-contain opacity-60"
    />
  );
}

function PanelCamera({ camera, name }: { camera: string; name: string }) {
  const picture = useRef<HTMLDivElement>(null);
  const { profile, snapshot } = useCameraStream(camera, picture);
  const [full, setFull] = useState(false);
  return (
    <li className="flex min-w-0 flex-col gap-1" data-testid="screen-camera">
      <div ref={picture} className="aspect-video w-full overflow-hidden rounded bg-black">
        {profile === undefined ? null : (
          <VideoPlayer
            cameraId={camera}
            cameraName={name}
            profile={profile}
            fill
            onState={(state) => {
              // While it asks again the still stays; only a stream, or another reason, takes it away.
              setFull((before) => isFull(state) || (before && state.kind === 'connecting'));
            }}
          >
            {full && snapshot ? <StillPicture camera={camera} name={name} /> : null}
          </VideoPlayer>
        )}
      </div>
      <TabLink to={`/devices/${camera}`} className="truncate text-xs underline">
        <bdi>{name}</bdi>
      </TabLink>
    </li>
  );
}

/** Whether a moment of the server is over, by the clock of the server. */
function useOver(until: string | undefined): boolean {
  const { live } = useOperation();
  const [over, setOver] = useState<string>();
  useEffect(() => {
    if (until === undefined) {
      return undefined;
    }
    const timer = setTimeout(
      () => {
        setOver(until);
      },
      Math.max(0, Date.parse(until) - (Date.now() + live.serverTimeOffsetMs)),
    );
    return () => {
      clearTimeout(timer);
    };
  }, [until, live]);
  return until !== undefined && over === until;
}

function Panel(props: { popup: Popup; onClose(): void; onShown(key: string, words: string): void }) {
  const { popup, onShown, onClose } = props;
  const t = useT('app');
  const { culture } = useCulture();
  const timeZone = useSiteTimeZone();
  const [run = '', number = ''] = popup.occasion.split('/');
  // Asked again when the rights of the person change (`RefetchOnRightsChange`): then with other cameras, or not at all.
  const { data, error } = useApiQuery<Screen>(
    '/api/v1/automation-screens/{run}/{number}',
    { path: { run, number } },
    {
      // Only this is an answer: after a short break the cameras still have to come up.
      retry: (count, failure) => failure.code !== 'aut.screen.not_found' && count < maxRetries,
      retryDelay: retryMs,
    },
  );
  const over = useOver(data?.until);
  const gone = over || error?.code === 'aut.screen.not_found';
  const closing = useRef(onClose);
  useEffect(() => {
    closing.current = onClose;
  });
  useEffect(() => {
    if (gone) {
      closing.current();
    }
  }, [gone]);
  const name = data === undefined ? '' : localize(data.automationName, culture);
  const words =
    data === undefined
      ? undefined
      : [t('automations.screen.announce', { name, count: data.cameras.length }), data.text]
          .filter((part) => part !== null)
          .join('. ');
  useEffect(() => {
    if (words !== undefined) {
      onShown(popup.occasion, words);
    }
  }, [words, popup.occasion, onShown]);
  if (data === undefined || gone) {
    return null;
  }
  return (
    <article
      aria-label={t('automations.screen.title', { name })}
      data-testid="automation-screen"
      className="flex flex-col gap-2 rounded border border-wp-border bg-wp-surface-raised p-3 text-wp-text shadow-lg"
    >
      <div className="flex items-start gap-2">
        <p className="min-w-0 flex-1 text-xs text-wp-text-muted">
          <bdi>{name}</bdi>{' '}
          <time dateTime={data.at}>
            {new Intl.DateTimeFormat(culture, { timeStyle: 'medium', timeZone }).format(new Date(data.at))}
          </time>
        </p>
        <button
          type="button"
          aria-label={t('automations.screen.close', { name })}
          className="rounded p-1 focus:outline-none focus:ring-2 focus:ring-wp-accent"
          onClick={onClose}
        >
          <X size={14} aria-hidden="true" />
        </button>
      </div>
      {data.text === null ? null : (
        <p className="whitespace-pre-line break-words font-medium" dir="auto">
          {data.text}
        </p>
      )}
      {data.cameras.length === 0 ? null : (
        <ul className={`grid gap-2 ${data.cameras.length > 1 ? 'grid-cols-2' : ''}`}>
          {data.cameras.map((camera) => (
            <PanelCamera key={camera.id} camera={camera.id} name={camera.name} />
          ))}
        </ul>
      )}
      {data.hidden === 0 ? null : (
        <p className="text-xs text-wp-text-muted">{t('automations.screen.hidden', { count: data.hidden })}</p>
      )}
    </article>
  );
}

/**
 * What automations show this person (AUT §7.9), under the questions and the alarms: live pictures beside the work, for the time the automation gives them. It takes no focus, and
 * nothing in the layouts of the person changes.
 */
export function ScreenPanels() {
  const { up, close } = usePopups('automation');
  // Each is said once, when the reader has finished its sentence.
  const said = useRef(new Set<string>());
  const [words, setWords] = useState('');
  const onShown = useCallback((key: string, text: string) => {
    if (!said.current.has(key)) {
      said.current.add(key);
      // The same words twice would not be read again.
      setWords((before) => (before === text ? `${text}\u00a0` : text));
    }
  }, []);
  // The region is there before its words are: they come with the answer of the service.
  return up.length === 0 && words === '' ? null : (
    <>
      <div role="status" className="sr-only">
        {words}
      </div>
      {up
        .slice(-maxScreenPanels)
        .reverse()
        .map((popup) => (
          <Panel
            key={`${popup.id}/${popup.occasion}`}
            popup={popup}
            onShown={onShown}
            onClose={() => {
              close([popup]);
            }}
          />
        ))}
    </>
  );
}
