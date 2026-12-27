import { useQueries } from '@tanstack/react-query';
import { useApiClient } from '@watchpoint/api-client/react';
import type { DeviceStateView } from '@watchpoint/live';
import { useCallback, useEffect, useMemo, useRef, useState } from 'react';

import type { DrawItem } from './drawList.ts';
import { bucketSeconds, replaced, returned, since, trendOf, type Sample, type Trend } from './series.ts';

/** The server's limit of one request (spec HIS §7.1). */
const perRequest = 100;

interface Line {
  readonly device: string;
  readonly property: string;
}

interface Batch {
  /** Sets a batch asked a second time apart from the first. */
  readonly asked: number;
  readonly minutes: number;
  readonly lines: readonly Line[];
}

interface Answer {
  readonly series: readonly {
    readonly device: string;
    readonly property: string;
    readonly points: readonly { readonly time: string; readonly avg: number }[] | null;
  }[];
}

const keyOf = (device: string, property: string, minutes: number) => `${device} ${property} ${String(minutes)}`;

function batchesOf(wanted: ReadonlyMap<number, readonly Line[]>, asked: number): Batch[] {
  return [...wanted].flatMap(([minutes, lines]) =>
    Array.from({ length: Math.ceil(lines.length / perRequest) }, (_, i) => ({
      asked,
      minutes,
      lines: lines.slice(i * perRequest, (i + 1) * perRequest),
    })),
  );
}

/** The current number of a property; `undefined` when it is not current or not a number. */
function numberOf(device: DeviceStateView | undefined, path: string): number | undefined {
  const quality = device?.effectiveQuality(path);
  if (device === undefined || (quality !== 'good' && quality !== 'uncertain')) {
    return undefined;
  }
  const value = device.properties[path]?.value;
  return value?.k === 'int' || value?.k === 'dec' ? Number(value.v) : undefined;
}

type Show = (ids: readonly string[], followed: ReadonlySet<string>) => void;

/**
 * The trends of the sparklines (spec SYN §7.2): the history of one is asked for once, when it is first on the screen;
 * live values are appended after. After a lost connection the history is asked for again, since what was missed is in it.
 */
export function useTrends(
  items: readonly DrawItem[],
  devices: ReadonlyMap<string, DeviceStateView>,
  connected: boolean,
): {
  readonly trends: ReadonlyMap<string, Trend>;
  /** The lowest and highest value of the lines of an item. */
  readonly ranges: ReadonlyMap<string, { readonly min: number; readonly max: number }>;
  readonly show: Show;
} {
  const api = useApiClient();
  const [batches, setBatches] = useState<readonly Batch[]>([]);
  const [epoch, setEpoch] = useState(0);
  const [clock, setClock] = useState(() => Date.now());
  // The live values of each line since its history was asked for: a cache of what was received, filled as it is drawn.
  const [live] = useState(() => new Map<string, Sample[]>());
  const lines = useMemo(
    () =>
      items.flatMap((item) =>
        item.widget?.kind === 'chart'
          ? // The lines of a chart share its scale, and are asked for when it is on the screen.
            item.widget.series.map((line, i) => ({
              id: `${item.id}/${String(i)}`,
              owner: item.id,
              device: line.device,
              property: line.property,
              minutes: 1_440,
              min: undefined,
              max: undefined,
            }))
          : item.trend !== undefined && item.device !== undefined && item.value !== undefined
            ? [{ id: item.id, owner: item.id, device: item.device, property: item.value.property, ...item.trend }]
            : [],
      ),
    [items],
  );

  useEffect(
    () =>
      connected
        ? undefined
        : () => {
            live.clear();
            setEpoch((was) => was + 1);
          },
    [connected, live],
  );
  // The line moves on once a bucket, and at least once a minute.
  const tick = Math.min(60_000, ...lines.map((l) => bucketSeconds(l.minutes) * 1_000));
  useEffect(() => {
    if (lines.length === 0) {
      return undefined;
    }
    const timer = setInterval(() => {
      setClock(Date.now());
    }, tick);
    return () => {
      clearInterval(timer);
    };
  }, [lines.length, tick]);

  const left = useRef(new Map<string, number>());

  /**
   * The sparklines on the screen and the devices followed: the history of those not asked for yet is asked for, and again
   * that of those that were not followed for a while.
   */
  const show = useCallback<Show>(
    (ids, followed) => {
      const shown = new Set(ids);
      const now = Date.now();
      const followable = lines.map((l) => ({
        ...l,
        key: keyOf(l.device, l.property, l.minutes),
        bucket: bucketSeconds(l.minutes),
      }));
      const back = new Set(returned(left.current, followed, followable, now).map((l) => l.key));
      setBatches((was) => {
        const asked = new Set(was.flatMap((b) => b.lines.map((l) => keyOf(l.device, l.property, b.minutes))));
        const fresh = new Map<number, Line[]>();
        const again = new Map<number, Line[]>();
        const done = new Set<string>();
        for (const { key, owner, minutes, device, property } of followable) {
          const to = asked.has(key) ? (back.has(key) ? again : undefined) : shown.has(owner) ? fresh : undefined;
          if (to !== undefined && !done.has(key)) {
            done.add(key);
            to.set(minutes, [...(to.get(minutes) ?? []), { device, property }]);
          }
        }
        // A later answer counts, so that the earlier one stays on the screen until it has come.
        const more = [...batchesOf(fresh, 0), ...batchesOf(again, now)];
        return more.length === 0 ? was : [...was, ...more];
      });
    },
    [lines],
  );

  const answers = useQueries({
    queries: batches.map((batch) => ({
      queryKey: ['synoptic-series', epoch, batch.asked, batch],
      queryFn: () => {
        const now = Date.now();
        return api.request('POST', '/api/v1/history/series', {
          body: {
            items: batch.lines,
            from: new Date(now - batch.minutes * 60_000).toISOString(),
            to: new Date(now).toISOString(),
            bucket: bucketSeconds(batch.minutes),
          },
        }) as Promise<Answer>;
      },
      enabled: connected,
      gcTime: 0,
      staleTime: Infinity,
      retry: false,
    })),
    combine: (results) => results.map((r) => ({ data: r.data, at: r.dataUpdatedAt })),
  });

  const gone = replaced(
    batches.map((b, i) => ({
      keys: b.lines.map((l) => keyOf(l.device, l.property, b.minutes)),
      answered: answers[i]?.data !== undefined,
    })),
  );
  if (gone.includes(true)) {
    setBatches(batches.filter((_, i) => !gone[i]));
  }

  const drawing = useMemo(() => {
    const history = new Map<string, { readonly at: number; readonly points: Sample[] }>();
    answers.forEach((answer, i) => {
      for (const line of answer.data?.series ?? []) {
        if (line.points !== null) {
          history.set(keyOf(line.device, line.property, batches[i]?.minutes ?? 0), {
            at: answer.at,
            points: line.points.map((p) => ({ time: Date.parse(p.time), value: p.avg })),
          });
        }
      }
    });
    const now = Math.max(clock, ...answers.map((a) => a.at));
    const trends = new Map<string, Trend>();
    const ranges = new Map<string, { min: number; max: number }>();
    const drawn: { id: string; past: Sample[]; samples: Sample[]; bucket: number; line: (typeof lines)[number] }[] = [];
    for (const line of lines) {
      const key = keyOf(line.device, line.property, line.minutes);
      const answer = history.get(key);
      // A line the server does not give has no trend, whatever the live values say.
      if (!connected || answer === undefined) {
        continue;
      }
      const past = answer.points;
      const bucket = bucketSeconds(line.minutes);
      const device = devices.get(line.device);
      const value = numberOf(device, line.property);
      let samples = since(live.get(key) ?? [], answer.at);
      const slot = (time: number) => Math.floor(time / (bucket * 1_000));
      if (value !== undefined) {
        samples = [
          ...samples.filter((s) => s.value === undefined || slot(s.time) !== slot(now)),
          { time: now, value },
        ].slice(-200);
        live.set(key, samples);
      } else if (device !== undefined && samples.at(-1)?.value !== undefined) {
        // A device that is followed and has no current reading: the line ends here. One not followed says nothing.
        samples = [...samples, { time: now, value }];
        live.set(key, samples);
      }
      drawn.push({ id: line.id, past, samples, bucket, line });
      const values = [...past, ...samples].flatMap((s) => (s.value === undefined ? [] : [s.value]));
      if (values.length > 0) {
        const was = ranges.get(line.owner);
        ranges.set(line.owner, {
          min: Math.min(was?.min ?? Infinity, ...values),
          max: Math.max(was?.max ?? -Infinity, ...values),
        });
      }
    }
    for (const { id, past, samples, bucket, line } of drawn) {
      const shared = ranges.get(line.owner);
      trends.set(
        id,
        trendOf(past, samples, { ...line, min: line.min ?? shared?.min, max: line.max ?? shared?.max, bucket, now }),
      );
    }
    return { trends, ranges };
  }, [answers, batches, lines, devices, connected, clock, live]);
  return { ...drawing, show };
}
