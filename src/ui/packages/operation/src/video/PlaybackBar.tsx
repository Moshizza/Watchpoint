import { useT } from '@watchpoint/i18n';
import { Button, DateTimeInput, IconButton, Select } from '@watchpoint/ui';
import { Pause, Play } from 'lucide-react';
import { useState, type ReactNode } from 'react';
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
    <Button
      key={ms}
      size="sm"
      aria-label={t('video.playback.back', { seconds: ms / 1000 })}
      title={t('video.playback.back', { seconds: ms / 1000 })}
      onClick={() => {
        props.onReplay(ms);
      }}
    >
      {t('video.playback.backShort', { seconds: ms / 1000 })}
    </Button>
  ));
}

/** Goes to a time that is typed, in the time zone of the site. */
function GoTo(props: { at(): number; onGo(at: number): void }) {
  const t = useT('app');
  const zone = useSiteTimeZone();
  const [to, setTo] = useState<Date>();
  if (to === undefined) {
    return (
      <Button
        size="sm"
        onClick={() => {
          setTo(new Date(props.at()));
        }}
      >
        {t('video.playback.goTo')}
      </Button>
    );
  }
  return (
    <form
      className="flex items-start gap-2"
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
      <Button type="submit" size="sm">
        {t('video.playback.go')}
      </Button>
      <Button
        size="sm"
        onClick={() => {
          setTo(undefined);
        }}
      >
        {t('dialog.cancel')}
      </Button>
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
        <Button
          key={what}
          size="sm"
          onClick={() => {
            setOpen({ what, at: at() });
          }}
        >
          {t(`video.${what}.button`)}
        </Button>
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
        <IconButton
          label={playLabel}
          size="sm"
          onClick={() => {
            onTake({ head, paused: !paused });
          }}
        >
          {paused ? <Play aria-hidden="true" /> : <Pause aria-hidden="true" />}
        </IconButton>
        <ReplayButtons
          onReplay={(ms) => {
            onTake(replay(take, ms));
          }}
        />
        <label className="flex items-center gap-2">
          {t('video.playback.speed')}
          <Select
            size="sm"
            className="w-auto!"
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
          </Select>
        </label>
        <GoTo at={() => head.at()} onGo={seek} />
        <Button size="sm" onClick={props.onLive}>
          {t('video.linked.live')}
        </Button>
        <RecordingTools
          camera={props.camera}
          cameras={props.cameras}
          cameraName={props.cameraName}
          at={() => head.at()}
        />
        {props.children}
        <span className="truncate py-1.5 text-wp-text-muted">{props.cameraName}</span>
      </div>
      <Timeline camera={props.camera} cameraName={props.cameraName} head={head} onSeek={seek} />
    </section>
  );
}
