import { useCulture, useT } from '@watchpoint/i18n';
import { BareButton, Button, cn, Select } from '@watchpoint/ui';
import { Camera, Maximize, Minimize, Move, Radio, X, ZoomOut } from 'lucide-react';
import { useEffect, useRef, useState, type DragEvent, type KeyboardEvent, type ReactNode, type RefObject } from 'react';
import { operationPermissions, usePermissions } from '../permissions/permissions.ts';
import { deviceTitle } from '../shared/names.ts';
import { droppedDevice, hasDevice } from '../shared/dragDevice.ts';
import { useDeviceReads } from '../shared/queries.ts';
import { CameraPicker } from './CameraPicker.tsx';
import { presetButtons, type Reading } from './joystick.ts';
import { overPicture } from './overPicture.ts';
import { replayMs } from './PlaybackBar.tsx';
import { PtzControls, type Hand } from './PtzControls.tsx';
import type { Take } from './recording.ts';
import { useCameraStream } from './useCameraStream.ts';
import { useZoom } from './usePicture.ts';
import { VideoPlayer } from './VideoPlayer.tsx';
import type { StreamChoice, WallTile } from './wall.ts';
import type { View } from './zoom.ts';

/** What a tile is called in a drag to another one. */
const tileType = 'application/x-watchpoint-tile';

/** Which part of the picture is shown. */
function MiniMap({ view }: { view: View }) {
  const size = `${100 / view.scale}%`;
  return (
    <div
      aria-hidden="true"
      data-testid="mini-map"
      className="pointer-events-none absolute bottom-2 end-2 aspect-video w-24 border border-white/80 bg-black/40"
    >
      <div
        className="absolute border-2 border-wp-accent bg-white/20"
        style={{ left: `${view.left * 100}%`, top: `${view.top * 100}%`, width: size, height: size }}
      />
    </div>
  );
}

/** Its words are the browser's tooltip: ours would lie over the tools of the other row. */
function Tool(props: { label: string; pressed?: boolean; onClick(): void; children: ReactNode }) {
  return (
    <Button
      aria-label={props.label}
      title={props.label}
      aria-pressed={props.pressed}
      size="sm"
      className={cn(overPicture, 'min-h-7! w-auto! min-w-7 px-1! pointer-coarse:min-h-10! pointer-coarse:min-w-10')}
      onClick={props.onClick}
    >
      {props.children}
    </Button>
  );
}

/** A position whose button was pressed before the camera could be moved is forgotten after this. */
const presetWaitMs = 3_000;

/** Lets the joystick move the camera of the tile that is used. */
function useStick(options: {
  stickRef: RefObject<((reading: Reading) => void) | null>;
  handRef: RefObject<Hand | null>;
  enabled: boolean;
  onStart(): void;
}) {
  const { stickRef, handRef, enabled } = options;
  const start = useRef(options.onStart);
  useEffect(() => {
    start.current = options.onStart;
  });
  useEffect(() => {
    if (!enabled) {
      return undefined;
    }
    // A stick that is held while another tile is chosen does not move that camera too.
    let rested = false;
    let held = false;
    let wanted: { index: number; until: number } | undefined;
    stickRef.current = ({ direction, pressed }) => {
      const { pan, tilt, zoom } = direction;
      const rests = pan === 0 && tilt === 0 && zoom === 0;
      rested ||= rests;
      const index = pressed.find((button) => button < presetButtons);
      if (index !== undefined) {
        wanted = { index, until: Date.now() + presetWaitMs };
      }
      if (handRef.current === null) {
        if ((rested && !rests) || index !== undefined) {
          start.current();
        }
        return;
      }
      if (rested && (held || !rests)) {
        held = !rests;
        handRef.current.move(direction);
      }
      if (wanted !== undefined && (Date.now() > wanted.until || handRef.current.preset(wanted.index))) {
        wanted = undefined;
      }
    };
    return () => {
      stickRef.current = null;
      if (held) {
        // The controls that are there now, not those of the beginning.
        // eslint-disable-next-line react-hooks/exhaustive-deps
        handRef.current?.move({ pan: 0, tilt: 0, zoom: 0 });
      }
    };
  }, [stickRef, handRef, enabled]);
}

/** Lets the joystick take a picture of the tile that is used. */
function usePictureRequest(pictureRef: RefObject<(() => void) | null>, enabled: boolean, onPicture: () => void) {
  const latest = useRef(onPicture);
  useEffect(() => {
    latest.current = onPicture;
  });
  useEffect(() => {
    if (!enabled) {
      return undefined;
    }
    pictureRef.current = () => {
      latest.current();
    };
    return () => {
      pictureRef.current = null;
    };
  }, [pictureRef, enabled]);
}

interface TileActions {
  onStream(stream: StreamChoice): void;
  /** Goes back by this much and plays the recording. */
  onReplay(ms: number): void;
  onLive(): void;
  /** The tile is the one the playback bar is for. */
  onFocus(): void;
  onClear(): void;
  /** Moving the camera begins or ends; one tile at a time. */
  onMoving(on: boolean): void;
  /** Takes a picture: of now, or of the recording that is shown. */
  onPicture(camera: string, name: string): void;
  moving: boolean;
  /** The tile that was used last: the joystick is for it. */
  active: boolean;
  /** Where the tile that is used says how to take its picture, for the button of a joystick. */
  pictureRef: RefObject<(() => void) | null>;
  /** Where a tile takes the joystick. */
  stickRef: RefObject<((reading: Reading) => void) | null>;
}

function CameraTile(props: TileActions & { index: number; tile: WallTile; take: Take | undefined }) {
  const { tile, index, take } = props;
  const t = useT('app');
  const { culture } = useCulture();
  const root = useRef<HTMLDivElement>(null);
  const picture = useRef<HTMLDivElement>(null);
  const { view, transform, onKey, reset } = useZoom(picture);
  const [full, setFull] = useState(false);
  const read = useDeviceReads([tile.camera]).get(tile.camera);
  const name = read?.data ? deviceTitle(read.data, culture) : t('video.wall.unknown');
  const { codes } = usePermissions();
  const handRef = useRef<Hand>(null);
  const { choosable, playback, profile, ptz, snapshot } = useCameraStream(
    tile.camera,
    picture,
    props.moving ? 1 : view.scale,
    tile.stream,
  );
  const movable = take === undefined && ptz.length > 0 && codes.includes(operationPermissions.videoPtz);
  // The whole picture is there then: a click is a place in what the camera sees.
  const moving = props.moving && movable;
  const zoomed = view.scale > 1 && !moving;
  usePictureRequest(props.pictureRef, props.active && snapshot, () => {
    props.onPicture(tile.camera, name);
  });
  useStick({
    stickRef: props.stickRef,
    handRef,
    enabled: props.active && movable,
    onStart: () => {
      props.onMoving(true);
    },
  });

  useEffect(() => {
    const changed = () => {
      setFull(document.fullscreenElement !== null && document.fullscreenElement === root.current);
    };
    document.addEventListener('fullscreenchange', changed);
    return () => {
      document.removeEventListener('fullscreenchange', changed);
    };
  }, []);
  const toggleFull = () => {
    void (full ? document.exitFullscreen() : root.current?.requestFullscreen())?.catch(() => undefined);
  };
  const onKeyDown = (event: KeyboardEvent) => {
    // A key that is held down is one press; only the zoom goes on.
    if (event.target !== event.currentTarget || (!moving && onKey(event)) || event.repeat) {
      return;
    }
    if (event.key === 'f') {
      toggleFull();
    } else if (event.key === 'Delete') {
      props.onClear();
    } else if (event.key === 'p' && movable) {
      props.onMoving(!moving);
    } else if (event.key === 'Escape' && moving) {
      props.onMoving(false);
    }
  };

  return (
    // The tile takes keys: zoom, full screen, removing its camera. Each has a button as well.
    // eslint-disable-next-line jsx-a11y/no-noninteractive-element-interactions
    <div
      ref={root}
      role="group"
      // eslint-disable-next-line jsx-a11y/no-noninteractive-tabindex
      tabIndex={0}
      aria-label={t('video.wall.tile', { number: index + 1, camera: name })}
      aria-keyshortcuts={`+ - 0 f Delete${movable ? ' p' : ''}`}
      data-tile={index}
      className="group relative h-full w-full overflow-hidden bg-black focus:outline-none focus-visible:ring-2 focus-visible:ring-wp-accent"
      onKeyDown={onKeyDown}
      onFocus={props.onFocus}
    >
      <div ref={picture} className="h-full w-full touch-none">
        {profile === undefined ? null : (
          <VideoPlayer
            key={tile.camera}
            cameraId={tile.camera}
            cameraName={name}
            profile={profile}
            recording={take}
            fill
            transform={moving ? 'none' : transform}
          />
        )}
      </div>
      {moving && (
        <PtzControls
          key={tile.camera}
          camera={tile.camera}
          cameraName={name}
          can={ptz}
          root={root}
          handRef={handRef}
          onClose={() => {
            props.onMoving(false);
          }}
        />
      )}
      <div className="pointer-events-none absolute inset-x-0 top-0 flex items-start gap-1 bg-linear-to-b from-black/70 to-transparent p-1 text-xs text-white">
        {/* Without a mouse the camera of a tile is chosen again from the list. */}
        {/* eslint-disable-next-line jsx-a11y/no-static-element-interactions */}
        <span
          draggable
          className="pointer-events-auto min-w-24 flex-1 cursor-grab truncate px-1 py-2"
          onDragStart={(event) => {
            event.dataTransfer.setData(tileType, String(index));
            event.dataTransfer.effectAllowed = 'move';
          }}
        >
          {name}
        </span>
        <div
          role="toolbar"
          aria-label={t('video.wall.tools', { camera: name })}
          className="flex flex-wrap items-center justify-end gap-1 opacity-0 focus-within:opacity-100 group-hover:opacity-100 group-focus:opacity-100 pointer-coarse:opacity-100"
        >
          {playback &&
            codes.includes(operationPermissions.videoPlayback) &&
            replayMs.map((ms) => (
              <Tool
                key={ms}
                label={t('video.playback.back', { seconds: ms / 1000 })}
                onClick={() => {
                  props.onReplay(ms);
                }}
              >
                <span aria-hidden="true">{t('video.playback.backShort', { seconds: ms / 1000 })}</span>
              </Tool>
            ))}
          {take !== undefined && (
            <Tool label={t('video.linked.live')} onClick={props.onLive}>
              <Radio aria-hidden="true" />
            </Tool>
          )}
          {choosable && take === undefined && (
            <Select
              aria-label={t('video.wall.stream')}
              size="sm"
              className={cn(
                overPicture,
                'w-auto! pointer-coarse:min-h-10 [&>svg]:text-white! [&>select]:py-0.75! [&>select]:ps-2! [&>select]:pe-8! [&>svg]:end-2!',
              )}
              value={tile.stream}
              onChange={(event) => {
                props.onStream(event.target.value as StreamChoice);
              }}
            >
              {(['auto', 'main', 'sub'] as const).map((stream) => (
                <option key={stream} value={stream}>
                  {t(`video.wall.streams.${stream}`)}
                </option>
              ))}
            </Select>
          )}
          {snapshot && (
            <Tool
              label={t('video.snapshot.button')}
              onClick={() => {
                props.onPicture(tile.camera, name);
              }}
            >
              <Camera aria-hidden="true" />
            </Tool>
          )}
          {movable && (
            <Tool
              label={t('video.ptz.move')}
              pressed={moving}
              onClick={() => {
                props.onMoving(!moving);
              }}
            >
              <Move aria-hidden="true" />
            </Tool>
          )}
          {zoomed && (
            <Tool label={t('video.wall.whole')} onClick={reset}>
              <ZoomOut aria-hidden="true" />
            </Tool>
          )}
          <Tool label={t(full ? 'video.wall.leaveFull' : 'video.wall.full')} onClick={toggleFull}>
            {full ? <Minimize aria-hidden="true" /> : <Maximize aria-hidden="true" />}
          </Tool>
          <Tool label={t('video.wall.clear')} onClick={props.onClear}>
            <X aria-hidden="true" />
          </Tool>
        </div>
      </div>
      {zoomed && <MiniMap view={view} />}
    </div>
  );
}

/** One tile of the wall: a camera, or a place for one. Cameras are dropped on it, or chosen from a list. */
export function VideoTile(
  props: TileActions & {
    index: number;
    tile: WallTile | null;
    /** The recording that plays instead of live. */
    take: Take | undefined;
    onDevice(device: string): void;
    onMove(from: number): void;
  },
) {
  const { index, tile, take, onDevice, onMove, ...actions } = props;
  const t = useT('app');
  const [over, setOver] = useState(false);
  const [picking, setPicking] = useState(false);
  const takes = (event: DragEvent) => hasDevice(event) || event.dataTransfer.types.includes(tileType);

  return (
    <div
      role="presentation"
      data-testid={`tile-${index + 1}`}
      className={`relative h-full min-h-0 min-w-0 ${over ? 'outline outline-2 outline-wp-accent' : ''}`}
      onDragOver={(event) => {
        if (takes(event)) {
          event.preventDefault();
          setOver(true);
        }
      }}
      onDragLeave={() => {
        setOver(false);
      }}
      onDrop={(event) => {
        setOver(false);
        const device = droppedDevice(event);
        const from = event.dataTransfer.getData(tileType);
        if (device !== undefined) {
          event.preventDefault();
          onDevice(device);
        } else if (from !== '') {
          event.preventDefault();
          onMove(Number(from));
        }
      }}
    >
      {tile !== null ? (
        <CameraTile key={tile.camera} index={index} tile={tile} take={take} {...actions} />
      ) : picking ? (
        <CameraPicker
          onPick={(camera) => {
            setPicking(false);
            onDevice(camera);
          }}
          onCancel={() => {
            setPicking(false);
          }}
        />
      ) : (
        <BareButton
          aria-label={t('video.wall.choose', { number: index + 1 })}
          className="flex h-full w-full flex-col items-center justify-center gap-1 rounded border border-dashed border-wp-control p-2 text-center text-sm text-wp-text-muted -outline-offset-2 hover:bg-wp-surface-raised"
          onClick={() => {
            setPicking(true);
          }}
        >
          {t('video.wall.empty')}
        </BareButton>
      )}
    </div>
  );
}
