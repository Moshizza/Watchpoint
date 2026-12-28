import { useApiQuery } from '@watchpoint/api-client/react';
import { useCulture, useT } from '@watchpoint/i18n';
import { Maximize, Minimize, X, ZoomOut } from 'lucide-react';
import { useEffect, useRef, useState, type DragEvent, type KeyboardEvent, type ReactNode } from 'react';
import { deviceTitle } from '../shared/names.ts';
import { droppedDevice, hasDevice } from '../shared/dragDevice.ts';
import { useDeviceReads } from '../shared/queries.ts';
import { CameraPicker } from './CameraPicker.tsx';
import { useProfile, useZoom } from './usePicture.ts';
import { VideoPlayer } from './VideoPlayer.tsx';
import type { StreamChoice, WallTile } from './wall.ts';
import type { View } from './zoom.ts';

/** What a camera can do (`GET /video/cameras/{id}/capabilities`, VID §11), as far as a tile uses it. */
interface CameraCapabilities {
  subStream: boolean;
}

/** What a tile is called in a drag to another one. */
const tileType = 'application/x-watchpoint-tile';

const toolClass =
  'pointer-events-auto rounded bg-black/60 p-1 text-white hover:bg-black focus:outline-none focus:ring-2 focus:ring-wp-accent';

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

function Tool(props: { label: string; onClick(): void; children: ReactNode }) {
  return (
    <button type="button" aria-label={props.label} title={props.label} className={toolClass} onClick={props.onClick}>
      {props.children}
    </button>
  );
}

function CameraTile(props: { index: number; tile: WallTile; onStream(stream: StreamChoice): void; onClear(): void }) {
  const { tile, index } = props;
  const t = useT('app');
  const { culture } = useCulture();
  const root = useRef<HTMLDivElement>(null);
  const picture = useRef<HTMLDivElement>(null);
  const { view, transform, onKey, reset } = useZoom(picture);
  const bySize = useProfile(picture, view.scale);
  const [full, setFull] = useState(false);
  const read = useDeviceReads([tile.camera]).get(tile.camera);
  const capabilities = useApiQuery<CameraCapabilities>(
    '/api/v1/video/cameras/{id}/capabilities',
    { path: { id: tile.camera } },
    { retry: false, staleTime: 300_000 },
  );
  const name = read?.data ? deviceTitle(read.data, culture) : t('video.wall.unknown');
  const choosable = capabilities.data?.subStream === true;
  // A camera that cannot be asked now says why in the player.
  const profile = capabilities.isPending || bySize === undefined ? undefined : choosable ? tileProfile() : 'main';

  function tileProfile() {
    return tile.stream === 'auto' ? bySize : tile.stream;
  }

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
    if (event.target !== event.currentTarget || onKey(event)) {
      return;
    }
    if (event.key === 'f') {
      toggleFull();
    } else if (event.key === 'Delete') {
      props.onClear();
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
      aria-keyshortcuts="+ - 0 f Delete"
      className="group relative h-full w-full overflow-hidden bg-black focus:outline-none focus-visible:ring-2 focus-visible:ring-wp-accent"
      onKeyDown={onKeyDown}
    >
      <div ref={picture} className="h-full w-full touch-none">
        {profile === undefined ? null : (
          <VideoPlayer
            key={tile.camera}
            cameraId={tile.camera}
            cameraName={name}
            profile={profile}
            fill
            transform={transform}
          />
        )}
      </div>
      <div className="pointer-events-none absolute inset-x-0 top-0 flex items-center gap-1 bg-linear-to-b from-black/70 to-transparent p-1 text-xs text-white">
        {/* Without a mouse the camera of a tile is chosen again from the list. */}
        {/* eslint-disable-next-line jsx-a11y/no-static-element-interactions */}
        <span
          draggable
          className="pointer-events-auto min-w-0 flex-1 cursor-grab truncate px-1"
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
          className="flex items-center gap-1 opacity-0 focus-within:opacity-100 group-hover:opacity-100 group-focus:opacity-100 pointer-coarse:opacity-100"
        >
          {choosable && (
            <select
              aria-label={t('video.wall.stream')}
              className="pointer-events-auto rounded bg-black/60 p-0.5 text-white focus:outline-none focus:ring-2 focus:ring-wp-accent"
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
            </select>
          )}
          {view.scale > 1 && (
            <Tool label={t('video.wall.whole')} onClick={reset}>
              <ZoomOut size={16} aria-hidden="true" />
            </Tool>
          )}
          <Tool label={t(full ? 'video.wall.leaveFull' : 'video.wall.full')} onClick={toggleFull}>
            {full ? <Minimize size={16} aria-hidden="true" /> : <Maximize size={16} aria-hidden="true" />}
          </Tool>
          <Tool label={t('video.wall.clear')} onClick={props.onClear}>
            <X size={16} aria-hidden="true" />
          </Tool>
        </div>
      </div>
      {view.scale > 1 && <MiniMap view={view} />}
    </div>
  );
}

/** One tile of the wall: a camera, or a place for one. Cameras are dropped on it, or chosen from a list. */
export function VideoTile(props: {
  index: number;
  tile: WallTile | null;
  onDevice(device: string): void;
  onMove(from: number): void;
  onStream(stream: StreamChoice): void;
  onClear(): void;
}) {
  const { index, tile } = props;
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
          props.onDevice(device);
        } else if (from !== '') {
          event.preventDefault();
          props.onMove(Number(from));
        }
      }}
    >
      {tile !== null ? (
        <CameraTile key={tile.camera} index={index} tile={tile} onStream={props.onStream} onClear={props.onClear} />
      ) : picking ? (
        <CameraPicker
          onPick={(camera) => {
            setPicking(false);
            props.onDevice(camera);
          }}
          onCancel={() => {
            setPicking(false);
          }}
        />
      ) : (
        <button
          type="button"
          aria-label={t('video.wall.choose', { number: index + 1 })}
          className="flex h-full w-full flex-col items-center justify-center gap-1 border border-dashed border-wp-border p-2 text-center text-sm text-wp-text-muted hover:bg-wp-surface-raised focus:outline-none focus:ring-2 focus:ring-wp-accent"
          onClick={() => {
            setPicking(true);
          }}
        >
          {t('video.wall.empty')}
        </button>
      )}
    </div>
  );
}
