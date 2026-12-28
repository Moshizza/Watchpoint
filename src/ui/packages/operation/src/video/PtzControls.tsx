import { ApiError } from '@watchpoint/api-client';
import { useT } from '@watchpoint/i18n';
import { ArrowDown, ArrowLeft, ArrowRight, ArrowUp, House, Minus, Plus } from 'lucide-react';
import { useEffect, useRef, useState, type PointerEvent, type ReactNode, type RefObject } from 'react';
import { useOperation } from '../app/context.tsx';
import { useErrorText } from '../shared/errors.ts';
import { useLocked } from '../shared/locked.ts';
import { requestAddress, type CameraCapabilities } from './api.ts';
import { areaOf, pictureBox, pointIn, type Point } from './picturePoint.ts';
import { createPtz, type Direction, type Holder, type Ptz, type PtzState } from './ptz.ts';
import { usePresets } from './useCameraStream.ts';
import { watchSeen } from './VideoPlayer.tsx';

type Feature = CameraCapabilities['ptz'][number];

/** Half of what the camera can; Shift gives all of it. */
const usualSpeed = 0.5;
const nothing: Direction = { pan: 0, tilt: 0, zoom: 0 };
const buttonClass =
  'pointer-events-auto rounded bg-black/60 p-1.5 text-white hover:bg-black focus:outline-none focus:ring-2 focus:ring-wp-accent disabled:opacity-50';

const keyDirections: Record<string, Partial<Direction>> = {
  ArrowLeft: { pan: -1 },
  ArrowRight: { pan: 1 },
  ArrowUp: { tilt: 1 },
  ArrowDown: { tilt: -1 },
  '+': { zoom: 1 },
  '=': { zoom: 1 },
  '-': { zoom: -1 },
};

/** The keys that are held, as one direction. */
function directionOf(keys: Iterable<string>, speed: number): Direction {
  const sum = { ...nothing };
  for (const key of keys) {
    const { pan = 0, tilt = 0, zoom = 0 } = keyDirections[key] ?? {};
    sum.pan += pan;
    sum.tilt += tilt;
    sum.zoom += zoom;
  }
  const one = (value: number) => Math.sign(value) * speed;
  return { pan: one(sum.pan), tilt: one(sum.tilt), zoom: one(sum.zoom) };
}

/** Moves as long as it is held, with the pointer or with Space or Enter. */
function Hold(props: {
  label: string;
  disabled: boolean;
  onHold(fast: boolean | undefined): void;
  children: ReactNode;
}) {
  const held = useRef(false);
  const begin = (fast: boolean) => {
    // The end of the last press may have been lost: a button that is disabled meanwhile does not hear of it.
    props.onHold(undefined);
    held.current = true;
    props.onHold(fast);
  };
  const end = () => {
    if (held.current) {
      held.current = false;
      props.onHold(undefined);
    }
  };
  return (
    <button
      type="button"
      aria-label={props.label}
      title={props.label}
      disabled={props.disabled}
      className={`${buttonClass} touch-none`}
      onPointerDown={(event) => {
        if (event.button === 0) {
          event.currentTarget.setPointerCapture(event.pointerId);
          begin(event.shiftKey);
        }
      }}
      onPointerUp={end}
      onPointerCancel={end}
      onLostPointerCapture={end}
      onContextMenu={(event) => {
        event.preventDefault();
      }}
      onKeyDown={(event) => {
        if (!event.repeat && (event.key === ' ' || event.key === 'Enter')) {
          begin(event.shiftKey);
        }
      }}
      onKeyUp={end}
      onBlur={end}
    >
      {props.children}
    </button>
  );
}

/** Who has the camera, and for how long if they do not move it any more. */
function HolderText({ holder }: { holder: Holder }) {
  const t = useT('app');
  const { live } = useOperation();
  const [now, setNow] = useState(() => Date.now());
  useEffect(() => {
    const timer = setInterval(() => {
      setNow(Date.now());
    }, 500);
    return () => {
      clearInterval(timer);
    };
  }, []);
  if (holder.by === null) {
    return null;
  }
  if (holder.mine) {
    return <span>{t('video.ptz.mine')}</span>;
  }
  // The time is the node's; this computer may be ahead or behind.
  const left = holder.until === null ? 0 : Date.parse(holder.until) - (now + live.serverTimeOffsetMs);
  return <span>{t('video.ptz.heldBy', { by: holder.by, seconds: Math.max(Math.ceil(left / 1_000), 0) })}</span>;
}

function Presets(props: { camera: string; disabled: boolean; onPreset(id: string): void }) {
  const t = useT('app');
  const errorText = useErrorText();
  const [open, setOpen] = useState(false);
  const { data, error } = usePresets(props.camera, true);
  return (
    <div className="relative">
      <button
        type="button"
        className={`${buttonClass} text-xs`}
        aria-expanded={open}
        onClick={() => {
          setOpen(!open);
        }}
      >
        {t('video.ptz.presets')}
      </button>
      {open && (
        <div className="pointer-events-auto absolute bottom-full end-0 mb-1 max-h-40 w-44 overflow-y-auto rounded bg-black/80 p-1 text-xs text-white">
          {error !== null && <p>{t('video.ptz.presetsError', { reason: errorText(error).title })}</p>}
          {data?.items.length === 0 && <p>{t('video.ptz.noPresets')}</p>}
          <ul aria-label={t('video.ptz.presets')}>
            {data?.items.map((preset, index) => (
              <li key={preset.id}>
                <button
                  type="button"
                  disabled={props.disabled}
                  className="w-full truncate rounded p-1 text-start hover:bg-white/20 focus:outline-none focus:ring-2 focus:ring-wp-accent"
                  onClick={() => {
                    setOpen(false);
                    props.onPreset(preset.id);
                  }}
                >
                  {index < 9 ? t('video.ptz.preset', { number: index + 1, name: preset.name }) : preset.name}
                </button>
              </li>
            ))}
          </ul>
        </div>
      )}
    </div>
  );
}

/** What a joystick does with the camera of the tile. */
export interface Hand {
  move(direction: Direction): void;
  /** Goes to one of the first nine saved positions, from 0; false when it is not known (yet). */
  preset(index: number): boolean;
}

/** Over the picture of a live tile: moves its camera (spec VID §9). While it is there, the camera has a connection of its own. */
export function PtzControls(props: {
  camera: string;
  cameraName: string;
  can: readonly Feature[];
  /** The tile: it has the keys and the picture. */
  root: RefObject<HTMLElement | null>;
  handRef: RefObject<Hand | null>;
  onClose(): void;
}) {
  const { camera, can, root, handRef } = props;
  const t = useT('app');
  const errorText = useErrorText();
  const { api, platform } = useOperation();
  const locked = useLocked();
  const [state, setState] = useState<PtzState>({ kind: 'connecting' });
  const [attempt, setAttempt] = useState(0);
  const [zoom, setZoom] = useState(0);
  const [drag, setDrag] = useState<{ from: Point; to: Point }>();
  const ptz = useRef<Ptz>(undefined);
  const presets = usePresets(camera, can.includes('presets')).data?.items;
  const latest = useRef({ presets, onClose: props.onClose });
  useEffect(() => {
    latest.current = { presets, onClose: props.onClose };
  });

  useEffect(() => {
    const { current: tile } = root;
    if (tile === null || locked) {
      return undefined;
    }
    const mine = createPtz({
      requestAddress: () =>
        requestAddress(api, platform.serverProfile().baseUrl, `/api/v1/video/cameras/${camera}/ptz/ticket`),
      onState: setState,
    });
    ptz.current = mine;
    const preset = (index: number) => {
      const found = latest.current.presets?.[index];
      if (found !== undefined) {
        mine.send({ action: 'preset', preset: found.id });
      }
      return found !== undefined;
    };
    handRef.current = { move: mine.move, preset };

    const keys = new Set<string>();
    const letGo = () => {
      if (keys.size > 0) {
        keys.clear();
        mine.move(nothing);
      }
    };
    const down = (event: KeyboardEvent) => {
      if (event.target !== tile || event.ctrlKey || event.metaKey || event.altKey) {
        return;
      }
      if (event.key in keyDirections) {
        event.preventDefault();
        if (!event.repeat) {
          keys.add(event.key);
          mine.move(directionOf(keys, event.shiftKey && event.key.startsWith('Arrow') ? 1 : usualSpeed));
        }
      } else if (/^[1-9]$/.test(event.key) && !event.repeat) {
        event.preventDefault();
        preset(Number(event.key) - 1);
      }
    };
    const up = (event: KeyboardEvent) => {
      // With Shift let go first, the same key has another name: then all end.
      if (keys.delete(event.key)) {
        mine.move(directionOf(keys, usualSpeed));
      } else if (event.key !== 'Shift') {
        letGo();
      }
    };
    tile.addEventListener('keydown', down);
    tile.addEventListener('keyup', up);
    tile.addEventListener('blur', letGo);
    // Nobody moves what they do not see.
    const unwatch = watchSeen(tile, (seen) => {
      if (!seen) {
        latest.current.onClose();
      }
    });
    return () => {
      tile.removeEventListener('keydown', down);
      tile.removeEventListener('keyup', up);
      tile.removeEventListener('blur', letGo);
      unwatch();
      handRef.current = null;
      ptz.current = undefined;
      mine.dispose(true);
    };
  }, [api, platform, camera, root, handRef, locked, attempt]);

  const ready = state.kind === 'ready';
  const { trouble, holder, refused } = state;
  const why =
    trouble === undefined
      ? undefined
      : trouble.kind === 'error'
        ? errorText(trouble.error).title
        : trouble.key === 'rightLost'
          ? t('video.ptz.rightLost')
          : trouble.key === 'signedOut' || trouble.key === 'cameraGone'
            ? t(`video.causes.${trouble.key}`)
            : t('video.ptz.lost');
  // Who has it comes in a message of its own, right after the refusal.
  const no =
    refused === undefined || (refused === 'video.ptz.locked' && typeof holder?.by !== 'string')
      ? undefined
      : errorText(new ApiError({ status: 0, code: refused, args: { by: holder?.by ?? '' } })).title;
  const hold = (direction: Partial<Direction>) => (fast: boolean | undefined) => {
    const speed = fast === true ? 1 : usualSpeed;
    const { pan = 0, tilt = 0, zoom: closer = 0 } = fast === undefined ? {} : direction;
    ptz.current?.move({ pan: pan * speed, tilt: tilt * speed, zoom: closer * speed });
  };
  const slide = (value: number) => {
    setZoom(value);
    ptz.current?.move({ ...nothing, zoom: value });
  };
  if (!ready && zoom !== 0) {
    setZoom(0); // Nothing is held over a cut.
  }
  /** A new press begins in the middle, also when the end of the last one was lost with the connection. */
  const grasp = () => {
    slide(0);
  };
  const springBack = () => {
    if (zoom !== 0) {
      slide(0);
    }
  };
  const at = (event: PointerEvent): Point | undefined => {
    const video = root.current?.querySelector('video');
    return video ? pointIn(video.getBoundingClientRect(), video, event) : undefined;
  };
  const points = can.includes('clickToCentre') || can.includes('areaZoom');
  const area = drag === undefined ? undefined : areaOf(drag.from, drag.to);
  const box = area === undefined ? undefined : root.current?.querySelector('video');

  return (
    <div className="pointer-events-none absolute inset-0" data-ptz={state.kind}>
      {points && ready && (
        <div
          data-testid="ptz-picture"
          aria-hidden="true"
          className="pointer-events-auto absolute inset-0 cursor-crosshair touch-none"
          onPointerDown={(event) => {
            const from = event.button === 0 ? at(event) : undefined;
            if (from?.inside === true) {
              event.currentTarget.setPointerCapture(event.pointerId);
              setDrag({ from, to: from });
            }
          }}
          onPointerMove={(event) => {
            const to = at(event);
            if (drag !== undefined && to !== undefined) {
              setDrag({ from: drag.from, to });
            }
          }}
          onPointerUp={(event) => {
            const to = at(event);
            setDrag(undefined);
            if (drag === undefined || to === undefined) {
              return;
            }
            const part = areaOf(drag.from, to);
            if (part === undefined) {
              if (can.includes('clickToCentre')) {
                ptz.current?.send({ action: 'centre', x: drag.from.x, y: drag.from.y });
              }
            } else if (can.includes('areaZoom')) {
              ptz.current?.send({ action: 'area', ...part });
            }
          }}
          onPointerCancel={() => {
            setDrag(undefined);
          }}
        >
          {area !== undefined && box && can.includes('areaZoom') && <AreaFrame video={box} area={area} />}
        </div>
      )}
      {/* Left is left in every language: it is the picture that moves. */}
      <div className="absolute inset-x-2 bottom-2 flex items-end justify-between gap-2 text-white" dir="ltr">
        {can.includes('continuousMove') ? (
          <div role="group" aria-label={t('video.ptz.pad', { camera: props.cameraName })} className="grid grid-cols-3">
            {(
              [
                ['up', { tilt: 1 }, ArrowUp, 'col-start-2'],
                ['left', { pan: -1 }, ArrowLeft, 'col-start-1 row-start-2'],
                ['right', { pan: 1 }, ArrowRight, 'col-start-3 row-start-2'],
                ['down', { tilt: -1 }, ArrowDown, 'col-start-2 row-start-3'],
              ] as const
            ).map(([name, direction, Icon, place]) => (
              <div key={name} className={place}>
                <Hold label={t(`video.ptz.${name}`)} disabled={!ready} onHold={hold(direction)}>
                  <Icon size={16} aria-hidden="true" />
                </Hold>
              </div>
            ))}
          </div>
        ) : (
          <span />
        )}
        <div className="flex flex-col items-end gap-1">
          {can.includes('continuousMove') && (
            <div className="pointer-events-auto flex items-center gap-1 rounded bg-black/60 px-1">
              <Minus size={14} aria-hidden="true" />
              <input
                type="range"
                min={-1}
                max={1}
                step={0.1}
                value={zoom}
                disabled={!ready}
                aria-label={t('video.ptz.zoom')}
                className="w-20"
                onChange={(event) => {
                  slide(Number(event.target.value));
                }}
                onPointerDown={grasp}
                onKeyDown={(event) => {
                  if (!event.repeat) {
                    grasp();
                  }
                }}
                onPointerUp={springBack}
                onPointerCancel={springBack}
                onKeyUp={springBack}
                onBlur={springBack}
              />
              <Plus size={14} aria-hidden="true" />
            </div>
          )}
          <div className="flex gap-1">
            {can.includes('home') && (
              <button
                type="button"
                className={buttonClass}
                aria-label={t('video.ptz.home')}
                title={t('video.ptz.home')}
                disabled={!ready}
                onClick={() => {
                  ptz.current?.send({ action: 'home' });
                }}
              >
                <House size={16} aria-hidden="true" />
              </button>
            )}
            {can.includes('presets') && (
              <Presets
                camera={camera}
                disabled={!ready}
                onPreset={(id) => {
                  ptz.current?.send({ action: 'preset', preset: id });
                }}
              />
            )}
          </div>
        </div>
      </div>
      <div className="absolute inset-x-2 top-9 flex flex-col items-center gap-1 text-center text-xs text-white">
        <div role="status" className="rounded bg-black/70 px-2 empty:hidden">
          {state.kind === 'connecting' && t('video.connecting')}
          {ready && holder !== undefined && <HolderText holder={holder} />}
        </div>
        {(why ?? no) !== undefined && (
          <p role="alert" className="rounded bg-black/70 px-2 py-0.5">
            {why ?? no}
          </p>
        )}
        {state.kind === 'ended' && (
          <button
            type="button"
            className={buttonClass}
            onClick={() => {
              setAttempt(attempt + 1);
            }}
          >
            {t('video.retry')}
          </button>
        )}
      </div>
    </div>
  );
}

/** The part of the picture that is drawn with the pointer, where the picture is. */
function AreaFrame(props: { video: HTMLVideoElement; area: { x: number; y: number; width: number; height: number } }) {
  const { video, area } = props;
  const { left, top, width, height } = pictureBox(video.getBoundingClientRect(), video);
  const { left: x, top: y } = video.getBoundingClientRect();
  return (
    <div
      data-testid="ptz-area"
      className="absolute border-2 border-wp-accent bg-white/20"
      style={{
        left: left - x + area.x * width,
        top: top - y + area.y * height,
        width: area.width * width,
        height: area.height * height,
      }}
    />
  );
}
