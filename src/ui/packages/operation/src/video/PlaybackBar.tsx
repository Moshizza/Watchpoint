import { useT } from '@watchpoint/i18n';
import { DateTimeInput } from '@watchpoint/ui';
import { Pause, Play } from 'lucide-react';
import { useState, type ReactNode } from 'react';
import { iconButtonClass, inputClass, secondaryButtonClass } from '../auth/styles.ts';
import { operationPermissions, usePermissions } from '../permissions/permissions.ts';
import { useSiteTimeZone } from '../shared/siteTime.ts';
import { replay, takeFrom, withSpeed, type Take } from './recording.ts';
import { BookmarkDialog } from './BookmarkDialog.tsx';
import { ExportDialog } from './ExportDialog.tsx';
import { SnapshotDialog } from './SnapshotDialog.tsx';
import { useCapabilities } from './useCameraStream.ts';
import { Timeline } from './Timeline.tsx';

/** How far the buttons for "again" go back. */
export const replayMs = [30_000, 10_000] as const;

export function ReplayButtons(props: { onReplay(ms: number): void }) {
  const t = useT('app');
  return replayMs.map((ms) => (
    <button
      key={ms}
      type="button"
      className={secondaryButtonClass}
      aria-label={t('video.playback.back', { seconds: ms / 1000 })}
      title={t('video.playback.back', { seconds: ms / 1000 })}
      onClick={() => {
        props.onReplay(ms);
      }}
    >
      {t('video.playback.backShort', { seconds: ms / 1000 })}
    </button>
  ));
}

/** Goes to a time that is typed, in the time zone of the site. */
function GoTo(props: { at(): number; onGo(at: number): void }) {
  const t = useT('app');
  const zone = useSiteTimeZone();
  const [to, setTo] = useState<Date>();
  if (to === undefined) {
    return (
      <button
        type="button"
        className={secondaryButtonClass}
        onClick={() => {
          setTo(new Date(props.at()));
        }}
      >
        {t('video.playback.goTo')}
      </button>
    );
  }
  return (
    <form
      className="flex items-start gap-1"
      onSubmit={(event) => {
        event.preventDefault();
        setTo(undefined);
        props.onGo(to.getTime());
      }}
    >
      <label>
        <span className="sr-only">{t('video.playback.time')}</span>
        <DateTimeInput timeZone={zone} value={to} onChange={setTo} />
      </label>
      <button type="submit" className={secondaryButtonClass}>
        {t('video.playback.go')}
      </button>
      <button
        type="button"
        className={secondaryButtonClass}
        onClick={() => {
          setTo(undefined);
        }}
      >
        {t('dialog.cancel')}
      </button>
    </form>
  );
}

/** What can be kept of a recording: a picture, a bookmark, a file (spec VID §10). */
function RecordingTools(props: {
  camera: string;
  cameras: readonly string[] | undefined;
  cameraName: string;
  at(): number;
}) {
  const { camera, cameraName, at } = props;
  const t = useT('app');
  const { codes } = usePermissions();
  const cameras = props.cameras ?? [camera];
  const all = useCapabilities(cameras).data;
  const [can] = useCapabilities([camera]).data;
  const [open, setOpen] = useState<{ what: 'snapshot' | 'bookmark' | 'export'; at: number }>();
  const [first, ...others] = all.map((one) => one?.exportFormats ?? []);
  const formats = (first ?? []).filter((format) => others.every((more) => more.includes(format)));
  const offered = [
    ...(can?.snapshot === true ? (['snapshot'] as const) : []),
    ...(can?.bookmarks === true ? (['bookmark'] as const) : []),
    ...(formats.length > 0 && codes.includes(operationPermissions.videoExport) ? (['export'] as const) : []),
  ];
  const close = () => {
    setOpen(undefined);
  };
  return (
    <>
      {offered.map((what) => (
        <button
          key={what}
          type="button"
          className={secondaryButtonClass}
          onClick={() => {
            setOpen({ what, at: at() });
          }}
        >
          {t(`video.${what}.button`)}
        </button>
      ))}
      {open?.what === 'snapshot' && (
        <SnapshotDialog camera={camera} cameraName={cameraName} at={open.at} onClose={close} />
      )}
      {open?.what === 'bookmark' && (
        <BookmarkDialog camera={camera} cameraName={cameraName} at={open.at} onClose={close} />
      )}
      {open?.what === 'export' && (
        <ExportDialog
          cameras={cameras}
          formats={formats}
          password={all.every((one) => one?.exportPassword === true)}
          at={open.at}
          onClose={close}
        />
      )}
    </>
  );
}

/** The time line and the controls of a recording (spec VID §8). */
export function PlaybackBar(props: {
  camera: string;
  /** All that play in step: they are exported together. */
  cameras?: readonly string[];
  cameraName: string;
  take: Take;
  speeds: readonly number[];
  onTake(take: Take): void;
  onLive(): void;
  children?: ReactNode;
}) {
  const { take, onTake } = props;
  const t = useT('app');
  const { head, paused } = take;
  const seek = (at: number) => {
    onTake(takeFrom(at, head.speed));
  };
  const playLabel = t(paused ? 'video.playback.play' : 'video.playback.pause');
  return (
    <section
      aria-label={t('video.playback.title', { camera: props.cameraName })}
      data-testid="playback"
      className="flex flex-col gap-1 text-sm"
    >
      <div className="flex flex-wrap items-start gap-2">
        <button
          type="button"
          className={iconButtonClass}
          aria-label={playLabel}
          title={playLabel}
          onClick={() => {
            onTake({ head, paused: !paused });
          }}
        >
          {paused ? <Play size={18} aria-hidden="true" /> : <Pause size={18} aria-hidden="true" />}
        </button>
        <ReplayButtons
          onReplay={(ms) => {
            onTake(replay(take, ms));
          }}
        />
        <label className="flex items-center gap-1">
          {t('video.playback.speed')}
          <select
            className={`${inputClass} w-auto py-1`}
            value={head.speed}
            onChange={(event) => {
              onTake(withSpeed(take, Number(event.target.value)));
            }}
          >
            {[...new Set([...props.speeds, head.speed])]
              .sort((a, b) => a - b)
              .map((speed) => (
                <option key={speed} value={speed}>
                  {t('video.playback.times', { speed })}
                </option>
              ))}
          </select>
        </label>
        <GoTo at={() => head.at()} onGo={seek} />
        <button type="button" className={secondaryButtonClass} onClick={props.onLive}>
          {t('video.linked.live')}
        </button>
        <RecordingTools
          camera={props.camera}
          cameras={props.cameras}
          cameraName={props.cameraName}
          at={() => head.at()}
        />
        {props.children}
        <span className="truncate py-1 text-wp-text-muted">{props.cameraName}</span>
      </div>
      <Timeline camera={props.camera} cameraName={props.cameraName} head={head} onSeek={seek} />
    </section>
  );
}
