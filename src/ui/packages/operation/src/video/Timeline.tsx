import { useQueries } from '@tanstack/react-query';
import type { ApiClient } from '@watchpoint/api-client';
import { useApiClient } from '@watchpoint/api-client/react';
import { useCulture, useT } from '@watchpoint/i18n';
import { ChevronLeft, ChevronRight, ZoomIn, ZoomOut } from 'lucide-react';
import { useEffect, useMemo, useRef, useState, type KeyboardEvent, type PointerEvent } from 'react';
import { iconButtonClass } from '../auth/styles.ts';
import { useErrorText } from '../shared/errors.ts';
import { useNow, useSiteTimeZone } from '../shared/siteTime.ts';
import type { RecordingTimeline } from './api.ts';
import {
  barsOf,
  levelAt,
  levels,
  marksOf,
  partsOf,
  startFor,
  ticksOf,
  usualLevel,
  zoomStart,
  type Bar,
  type Level,
} from './line.ts';
import type { Head } from './recording.ts';
import { useHeadTime } from './VideoPlayer.tsx';

/** After the last key this long nothing moves: the line was let go. */
const letGoMs = 600;

/** The recordings of the part that is seen, asked for in fixed parts that are kept a while. */
function useTimeline(camera: string, start: number, span: number) {
  const api = useApiClient() as Pick<ApiClient, 'request'>;
  const now = useNow(30_000);
  return useQueries({
    queries: partsOf(start, span, now).map(({ from, to }) => {
      const query = new URLSearchParams({ from: new Date(from).toISOString(), to: new Date(to).toISOString() });
      return {
        queryKey: ['video.timeline', camera, from, to],
        queryFn: () =>
          api.request(
            'GET',
            `/api/v1/video/cameras/${camera}/timeline?${query.toString()}`,
          ) as Promise<RecordingTimeline>,
        retry: false,
        // The part of now grows, the others only when a bookmark is set.
        staleTime: to > now ? 30_000 : 300_000,
        ...(to > now ? { refetchInterval: 60_000 } : {}),
      };
    }),
    combine: (results) => ({
      pending: results.some((result) => result.isPending),
      error: results.find((result) => result.error !== null)?.error,
      recordings: results.flatMap((result) => result.data?.recordings ?? []),
      motion: results.flatMap((result) => result.data?.motion ?? []),
      bookmarks: results.flatMap((result) => result.data?.bookmarks ?? []),
    }),
  });
}

function Bars(props: { bars: readonly Bar[]; kind: string; className: string }) {
  return props.bars.map((bar) => (
    <div
      key={bar.left}
      data-testid={`timeline-${props.kind}`}
      className={`pointer-events-none absolute ${props.className}`}
      style={{ left: `${bar.left}%`, width: `max(1px, ${bar.width}%)` }}
    />
  ));
}

const scaleFormat = ({ step }: Level): Intl.DateTimeFormatOptions =>
  step >= 86_400_000
    ? { weekday: 'short', day: 'numeric', month: 'numeric' }
    : step >= 60_000
      ? { hour: 'numeric', minute: '2-digit' }
      : { hour: 'numeric', minute: '2-digit', second: '2-digit' };

/**
 * When a camera was recorded, and where its recording is (spec VID §8). Time goes from left to right in every language, as on the
 * recorders. A jump is a request and a record in the audit, so it happens when the line is let go, not on the way.
 */
export function Timeline(props: { camera: string; cameraName: string; head: Head; onSeek(at: number): void }) {
  const { camera, head, onSeek } = props;
  const t = useT('app');
  const { culture } = useCulture();
  const timeZone = useSiteTimeZone();
  const errorText = useErrorText();
  const line = useRef<HTMLDivElement>(null);
  const at = useHeadTime(head);
  const [index, setIndex] = useState(usualLevel);
  const level = levelAt(index);
  const [base, setBase] = useState(() => at - (level.span * 3) / 4);
  /** The person looks at another part: the line does not run after the recording until it jumps. */
  const [away, setAway] = useState<Head>();
  /** Where the line is held. */
  const [held, setHeld] = useState<number>();
  const timer = useRef<ReturnType<typeof setTimeout>>(undefined);

  const start = away === head || held !== undefined ? base : startFor(base, level.span, at);
  if (start !== base) {
    setBase(start);
  }
  const { recordings, motion, bookmarks, error, pending } = useTimeline(camera, start, level.span);
  const shown = held ?? at;
  const place = ((shown - start) / level.span) * 100;
  const ticks = useMemo(() => ticksOf(start, level, timeZone), [start, level, timeZone]);
  const scale = new Intl.DateTimeFormat(culture, { ...scaleFormat(level), timeZone });
  const exact = new Intl.DateTimeFormat(culture, { dateStyle: 'medium', timeStyle: 'medium', timeZone });

  const zoom = (by: number, around: number) => {
    const next = Math.min(Math.max(index + by, 0), levels.length - 1);
    if (next !== index) {
      setBase(zoomStart(start, level, levelAt(next), around));
      setIndex(next);
    }
  };
  const inside = at >= start && at <= start + level.span ? at : start + level.span / 2;
  const move = (by: number) => {
    setBase(start + by * level.span);
    setAway(head);
  };
  const jump = (to: number) => {
    clearTimeout(timer.current);
    setHeld(undefined);
    setAway(undefined);
    onSeek(to);
  };
  const drop = () => {
    clearTimeout(timer.current);
    setHeld(undefined);
  };

  // React listens to the wheel passively, and the page would scroll under the line.
  const wheel = useRef<(event: WheelEvent) => void>(undefined);
  useEffect(() => {
    wheel.current = (event) => {
      event.preventDefault();
      zoom(event.deltaY < 0 ? -1 : 1, timeAt(event.clientX));
    };
  });
  useEffect(() => {
    const { current } = line;
    const turn = (event: WheelEvent) => {
      wheel.current?.(event);
    };
    current?.addEventListener('wheel', turn, { passive: false });
    return () => {
      current?.removeEventListener('wheel', turn);
      clearTimeout(timer.current);
    };
  }, []);

  function timeAt(x: number): number {
    const box = line.current?.getBoundingClientRect();
    const part = box === undefined || box.width === 0 ? 0 : (x - box.left) / box.width;
    return start + Math.min(Math.max(part, 0), 1) * level.span;
  }
  const hold = (event: PointerEvent) => {
    setHeld(Math.min(timeAt(event.clientX), Date.now()));
  };
  const onKeyDown = (event: KeyboardEvent) => {
    const steps: Partial<Record<string, number>> = {
      ArrowLeft: -level.span / 60,
      ArrowDown: -level.span / 60,
      ArrowRight: level.span / 60,
      ArrowUp: level.span / 60,
      PageDown: -level.span / 10,
      PageUp: level.span / 10,
    };
    const by = steps[event.key];
    if (by !== undefined) {
      event.preventDefault();
      clearTimeout(timer.current);
      const next = Math.min(shown + by, Date.now());
      setHeld(next);
      setBase(startFor(start, level.span, next));
    } else if (event.key === 'Enter' && held !== undefined) {
      jump(held);
    } else if (event.key === 'Escape' && held !== undefined) {
      event.stopPropagation();
      drop();
    } else if (event.key === '+' || event.key === '-') {
      zoom(event.key === '+' ? -1 : 1, inside);
    }
  };
  const onKeyUp = () => {
    if (held !== undefined) {
      clearTimeout(timer.current);
      timer.current = setTimeout(() => {
        jump(held);
      }, letGoMs);
    }
  };

  return (
    <div className="flex flex-col gap-1" data-testid="timeline" dir="ltr">
      <div className="flex items-center gap-1">
        <button
          type="button"
          className={iconButtonClass}
          aria-label={t('video.playback.earlier')}
          title={t('video.playback.earlier')}
          onClick={() => {
            move(-0.5);
          }}
        >
          <ChevronLeft size={16} aria-hidden="true" />
        </button>
        <div className="relative h-16 min-w-0 flex-1">
          <div
            ref={line}
            role="slider"
            tabIndex={0}
            aria-label={t('video.playback.line', { camera: props.cameraName })}
            aria-valuemin={Math.round(start / 1000)}
            aria-valuemax={Math.round((start + level.span) / 1000)}
            aria-valuenow={Math.round(shown / 1000)}
            aria-valuetext={exact.format(shown)}
            className="absolute inset-0 cursor-pointer touch-none overflow-hidden rounded border border-wp-border bg-wp-surface focus:outline-none focus-visible:ring-2 focus-visible:ring-wp-accent"
            onPointerDown={(event) => {
              if (event.button === 0) {
                clearTimeout(timer.current);
                line.current?.setPointerCapture?.(event.pointerId);
                hold(event);
              }
            }}
            onPointerMove={(event) => {
              if (held !== undefined && event.buttons !== 0) {
                hold(event);
              }
            }}
            onPointerUp={(event) => {
              if (held !== undefined) {
                jump(Math.min(timeAt(event.clientX), Date.now()));
              }
            }}
            onPointerCancel={drop}
            onKeyDown={onKeyDown}
            onKeyUp={onKeyUp}
            onBlur={drop}
          >
            <Bars
              kind="recording"
              className="bottom-5 h-3 bg-wp-accent/60"
              bars={barsOf(recordings, start, level.span)}
            />
            <Bars
              kind="motion"
              className="bottom-5 h-1.5 bg-wp-state-warning"
              bars={barsOf(motion, start, level.span)}
            />
            {ticks.map((tick) => (
              <span
                key={tick.at}
                aria-hidden="true"
                className="pointer-events-none absolute bottom-0 h-5 whitespace-nowrap border-s border-wp-border ps-1 text-xs text-wp-text-muted"
                style={{ left: `${tick.left}%` }}
              >
                {scale.format(tick.at)}
              </span>
            ))}
            {place >= 0 && place <= 100 && (
              <div
                data-testid="timeline-position"
                className="pointer-events-none absolute inset-y-0 w-0.5 bg-wp-text"
                style={{ left: `${place}%` }}
              />
            )}
          </div>
          {marksOf(bookmarks, start, level.span).map((mark) => {
            const label = t('video.playback.bookmark', {
              time: exact.format(mark.at),
              text: mark.texts[0] ?? '',
              others: mark.texts.length - 1,
            });
            return (
              <button
                key={mark.at}
                type="button"
                aria-label={label}
                title={label}
                className="absolute top-1 h-4 w-3 rounded-sm bg-wp-state-normal focus:outline-none focus:ring-2 focus:ring-wp-accent"
                style={{ left: `${mark.left}%`, transform: 'translateX(-50%)' }}
                onClick={() => {
                  jump(mark.at);
                }}
              />
            );
          })}
        </div>
        <button
          type="button"
          className={iconButtonClass}
          aria-label={t('video.playback.later')}
          title={t('video.playback.later')}
          onClick={() => {
            move(0.5);
          }}
        >
          <ChevronRight size={16} aria-hidden="true" />
        </button>
        <button
          type="button"
          className={iconButtonClass}
          aria-label={t('video.playback.closer')}
          title={t('video.playback.closer')}
          disabled={index === 0}
          onClick={() => {
            zoom(-1, inside);
          }}
        >
          <ZoomIn size={16} aria-hidden="true" />
        </button>
        <button
          type="button"
          className={iconButtonClass}
          aria-label={t('video.playback.wider')}
          title={t('video.playback.wider')}
          disabled={index === levels.length - 1}
          onClick={() => {
            zoom(1, inside);
          }}
        >
          <ZoomOut size={16} aria-hidden="true" />
        </button>
      </div>
      <p role="status" dir="auto" className="min-h-4 text-xs text-wp-text-muted">
        {error != null
          ? t('video.playback.notRead', { reason: errorText(error).title })
          : held !== undefined
            ? exact.format(held)
            : !pending && recordings.length === 0
              ? t('video.playback.nothing')
              : ''}
      </p>
    </div>
  );
}
