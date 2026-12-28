import { useCulture, useT } from '@watchpoint/i18n';
import { ConfirmDialog } from '@watchpoint/ui';
import { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import { useParams } from 'react-router';
import { useOperation } from '../app/context.tsx';
import { inputClass, secondaryButtonClass } from '../auth/styles.ts';
import { useErrorText } from '../shared/errors.ts';
import { deviceTitle } from '../shared/names.ts';
import { NotFoundPage } from '../shared/NotFoundPage.tsx';
import { usePreferences } from '../shared/preferences.ts';
import { useDeviceReads } from '../shared/queries.ts';
import { useTabs } from '../shell/tabs.tsx';
import { useCamerasOf } from './cameras.ts';
import { PlaybackBar } from './PlaybackBar.tsx';
import { createHead, replay, type Take } from './recording.ts';
import { createGroup } from './step.ts';
import { useSpeeds } from './useCameraStream.ts';
import { VideoTile } from './VideoTile.tsx';
import {
  gridOf,
  maxColumns,
  maxRows,
  placeCameras,
  readSaved,
  readWall,
  setTile,
  shapeIds,
  shownTiles,
  swapTiles,
  type SavedWall,
  type ShapeId,
  type Wall,
} from './wall.ts';

const wallKey = 'video.wall';
const savedKey = 'video.layouts';

/** The wall of the person, or one of their layouts; every change is kept at once. */
function useWall(id: string | undefined) {
  const preferences = usePreferences();
  const [saved, setSaved] = useState(() => readSaved(preferences.read<unknown>(savedKey, [])));
  const [own, setOwn] = useState(() => readWall(preferences.read<unknown>(wallKey, null)));
  const layout = saved.find((entry) => entry.id === id);

  // Read again before each change: another window may have changed another layout meanwhile.
  const changeSaved = useCallback(
    (change: (all: SavedWall[]) => SavedWall[]) => {
      const next = change(readSaved(preferences.read<unknown>(savedKey, [])));
      preferences.write(savedKey, next);
      setSaved(next);
    },
    [preferences],
  );
  const change = useCallback(
    (next: (wall: Wall) => Wall) => {
      if (id === undefined) {
        const wall = next(readWall(preferences.read<unknown>(wallKey, null)));
        preferences.write(wallKey, wall);
        setOwn(wall);
      } else {
        changeSaved((all) => all.map((entry) => (entry.id === id ? { ...entry, ...next(entry) } : entry)));
      }
    },
    [id, preferences, changeSaved],
  );
  return { saved, wall: id === undefined ? own : layout, change, changeSaved };
}

/** The tiles that play a recording, by their number. Nothing of it is kept: a wall that is opened again is live. */
function useTakes(wall: Wall | undefined) {
  const [takes, setTakes] = useState<ReadonlyMap<number, Take>>(new Map());
  const [inStep, setInStep] = useState(false);
  const [active, setActive] = useState(0);
  const count = wall === undefined ? 0 : gridOf(wall).count;
  const seen = useMemo(
    () => new Map([...takes].filter(([index]) => index < count).sort(([a], [b]) => a - b)),
    [takes, count],
  );
  const together = inStep && seen.size > 1;

  // What the clock and its rests know lives until somebody asks for another moment, not until the next correction.
  const [asked, setAsked] = useState(0);
  const current = useRef(seen);
  useEffect(() => {
    current.current = seen;
  }, [seen]);
  useEffect(() => {
    if (!together) {
      return undefined;
    }
    const group = createGroup();
    const timer = setInterval(() => {
      const corrections = group.look(new Map([...current.current].map(([index, take]) => [index, take.head])));
      if (corrections.size > 0) {
        setTakes(
          (all) =>
            new Map(
              [...all].map(([index, take]) => {
                const head = corrections.get(index);
                return [index, head === undefined ? take : { ...take, head }];
              }),
            ),
        );
      }
    }, 1_000);
    return () => {
      clearInterval(timer);
    };
  }, [together, asked]);

  const leader = seen.has(active) ? active : ([...seen.keys()][0] ?? 0);
  return {
    takes: seen,
    /** The tile the bar is for. */
    leader,
    inStep,
    setActive,
    /** What one does, all do that are in step: each gets a request of its own for the same moment. */
    set(index: number, next: Take) {
      setAsked((n) => n + 1);
      const others = inStep ? [...seen.keys()].filter((other) => other !== index) : [];
      setTakes(
        (all) =>
          new Map([
            ...all,
            ...others.map(
              (other) => [other, { head: createHead(next.head.at(), next.head.speed), paused: next.paused }] as const,
            ),
            [index, next],
          ]),
      );
    },
    remove(...indexes: number[]) {
      setTakes((all) => new Map([...all].filter(([index]) => !indexes.includes(index))));
    },
    swap(from: number, to: number) {
      setTakes((all) => new Map([...all].map(([i, take]) => [i === from ? to : i === to ? from : i, take])));
    },
    step(on: boolean) {
      setInStep(on);
      const take = seen.get(leader);
      if (on && take !== undefined) {
        const at = take.head.at();
        setTakes(
          (all) =>
            new Map(
              [...all].map(([index, other]) => [
                index,
                index === leader ? other : { head: createHead(at, take.head.speed), paused: take.paused },
              ]),
            ),
        );
      }
    },
  };
}

function Size(props: { label: string; value: number; max: number; onChange(value: number): void }) {
  return (
    <label className="flex items-center gap-1">
      {props.label}
      <select
        aria-label={props.label}
        className={`${inputClass} w-auto py-1`}
        value={props.value}
        onChange={(event) => {
          props.onChange(Number(event.target.value));
        }}
      >
        {Array.from({ length: props.max }, (_, index) => (
          <option key={index} value={index + 1}>
            {index + 1}
          </option>
        ))}
      </select>
    </label>
  );
}

/** `/video` and `/video/:id`: cameras in tiles (spec VID §8). */
export function VideoWall() {
  const { id } = useParams();
  return <OneWall key={id ?? ''} id={id} />;
}

/** The bar for the tile that was used last, among those that play a recording. */
function WallPlayback({ wall, state }: { wall: Wall; state: ReturnType<typeof useTakes> }) {
  const t = useT('app');
  const { culture } = useCulture();
  const { takes, leader, inStep } = state;
  const take = takes.get(leader);
  const camera = wall.tiles[leader]?.camera;
  const cameras = inStep ? [...takes.keys()].flatMap((index) => wall.tiles[index]?.camera ?? []) : [camera ?? ''];
  const speeds = useSpeeds(camera === undefined ? [] : cameras);
  const read = useDeviceReads(camera === undefined ? [] : [camera]).get(camera ?? '');
  if (take === undefined || camera === undefined) {
    return null;
  }
  return (
    <PlaybackBar
      key={`${leader} ${camera}`}
      camera={camera}
      cameraName={read?.data ? deviceTitle(read.data, culture) : t('video.wall.unknown')}
      take={take}
      speeds={speeds}
      onTake={(next) => {
        state.set(leader, next);
      }}
      onLive={() => {
        state.remove(...(inStep ? takes.keys() : [leader]));
      }}
    >
      {takes.size > 1 && (
        <label className="flex items-center gap-1">
          <input
            type="checkbox"
            checked={inStep}
            onChange={(event) => {
              state.step(event.target.checked);
            }}
          />
          {t('video.playback.inStep', { count: takes.size })}
        </label>
      )}
    </PlaybackBar>
  );
}

function OneWall({ id }: { id: string | undefined }) {
  const t = useT('app');
  const errorText = useErrorText();
  const { platform } = useOperation();
  const { navigate } = useTabs();
  const camerasOf = useCamerasOf();
  const { saved, wall, change, changeSaved } = useWall(id);
  const state = useTakes(wall);
  const [naming, setNaming] = useState<string>();
  const [removing, setRemoving] = useState(false);
  const [note, setNote] = useState('');

  if (wall === undefined) {
    return <NotFoundPage title={t('video.wall.noLayout')} />;
  }
  const grid = gridOf(wall);
  const drop = async (index: number, device: string) => {
    setNote('');
    try {
      const cameras = await camerasOf(device);
      if (cameras.length === 0) {
        setNote(t('video.wall.noCamera'));
      } else {
        change((current) => placeCameras(current, index, cameras));
        state.remove(index);
      }
    } catch (error) {
      setNote(errorText(error).title);
    }
  };
  const save = () => {
    const name = naming?.trim() ?? '';
    if (name === '') {
      return;
    }
    const created: SavedWall = { ...wall, id: crypto.randomUUID(), name };
    changeSaved((all) => [...all, created]);
    setNaming(undefined);
    navigate(`/video/${created.id}`);
  };
  const openWindow = platform.openInNewWindow?.bind(platform);

  return (
    <section aria-label={t('video.title')} className="flex h-full min-h-96 flex-col gap-2">
      <div className="flex flex-wrap items-center gap-3 text-sm">
        <label className="flex items-center gap-1">
          {t('video.wall.layout')}
          <select
            aria-label={t('video.wall.layout')}
            className={`${inputClass} w-auto py-1`}
            value={id ?? ''}
            onChange={(event) => {
              navigate(event.target.value === '' ? '/video' : `/video/${event.target.value}`);
            }}
          >
            <option value="">{t('video.wall.free')}</option>
            {saved.map((entry) => (
              <option key={entry.id} value={entry.id}>
                {entry.name}
              </option>
            ))}
          </select>
        </label>
        <label className="flex items-center gap-1">
          {t('video.wall.shape')}
          <select
            aria-label={t('video.wall.shape')}
            className={`${inputClass} w-auto py-1`}
            value={wall.shape}
            onChange={(event) => {
              const shape = event.target.value as ShapeId;
              change((current) => ({ ...current, shape }));
            }}
          >
            {shapeIds.map((shape) => (
              <option key={shape} value={shape}>
                {t(`video.wall.shapes.${shape}`)}
              </option>
            ))}
          </select>
        </label>
        {wall.shape === 'custom' && (
          <>
            <Size
              label={t('video.wall.columns')}
              value={wall.columns}
              max={maxColumns}
              onChange={(columns) => {
                change((current) => ({ ...current, columns }));
              }}
            />
            <Size
              label={t('video.wall.rows')}
              value={wall.rows}
              max={maxRows}
              onChange={(rows) => {
                change((current) => ({ ...current, rows }));
              }}
            />
          </>
        )}
        {naming === undefined ? (
          <button
            type="button"
            className={secondaryButtonClass}
            onClick={() => {
              setNaming('');
            }}
          >
            {t('video.wall.saveAs')}
          </button>
        ) : (
          <form
            className="flex items-center gap-1"
            onSubmit={(event) => {
              event.preventDefault();
              save();
            }}
          >
            <input
              aria-label={t('video.wall.name')}
              placeholder={t('video.wall.name')}
              maxLength={80}
              className={`${inputClass} w-48 py-1`}
              value={naming}
              onChange={(event) => {
                setNaming(event.target.value);
              }}
            />
            <button type="submit" disabled={naming.trim() === ''} className={secondaryButtonClass}>
              {t('video.wall.save')}
            </button>
            <button
              type="button"
              className={secondaryButtonClass}
              onClick={() => {
                setNaming(undefined);
              }}
            >
              {t('dialog.cancel')}
            </button>
          </form>
        )}
        {id !== undefined && (
          <button
            type="button"
            className={secondaryButtonClass}
            onClick={() => {
              setRemoving(true);
            }}
          >
            {t('video.wall.remove')}
          </button>
        )}
        {openWindow !== undefined && (
          <button
            type="button"
            className={secondaryButtonClass}
            onClick={() => {
              openWindow(id === undefined ? '/video' : `/video/${id}`);
            }}
          >
            {t('video.wall.window')}
          </button>
        )}
        <span role="status" className="text-wp-state-warning">
          {note}
        </span>
      </div>
      <div
        data-testid="wall"
        className="grid min-h-0 flex-1 gap-1"
        style={{
          gridTemplateColumns: `repeat(${grid.columns}, minmax(0, 1fr))`,
          gridTemplateRows: `repeat(${grid.rows}, minmax(0, 1fr))`,
        }}
      >
        {shownTiles(wall).map((tile, index) => (
          <div
            key={index}
            className="min-h-0 min-w-0"
            style={index === 0 ? { gridColumn: `span ${grid.first}`, gridRow: `span ${grid.first}` } : undefined}
          >
            <VideoTile
              index={index}
              tile={tile}
              take={tile === null ? undefined : state.takes.get(index)}
              onDevice={(device) => {
                void drop(index, device);
              }}
              onMove={(from) => {
                change((current) => swapTiles(current, from, index));
                state.swap(from, index);
              }}
              onStream={(stream) => {
                change((current) => setTile(current, index, tile === null ? null : { ...tile, stream }));
              }}
              onReplay={(ms) => {
                state.setActive(index);
                state.set(index, replay(state.takes.get(index), ms));
              }}
              onLive={() => {
                state.remove(...(state.inStep && state.takes.has(index) ? state.takes.keys() : [index]));
              }}
              onFocus={() => {
                state.setActive(index);
              }}
              onClear={() => {
                state.remove(index);
                change((current) => setTile(current, index, null));
              }}
            />
          </div>
        ))}
      </div>
      <WallPlayback wall={wall} state={state} />
      <ConfirmDialog
        open={removing}
        onOpenChange={setRemoving}
        title={t('video.wall.remove')}
        description={t('video.wall.removeText', { name: saved.find((entry) => entry.id === id)?.name ?? '' })}
        onConfirm={() => {
          changeSaved((all) => all.filter((entry) => entry.id !== id));
          navigate('/video', { replace: true });
        }}
      />
    </section>
  );
}
