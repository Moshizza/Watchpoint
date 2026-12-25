import { useQueries } from '@tanstack/react-query';
import { useApiClient } from '@watchpoint/api-client/react';
import type { DeviceStateView } from '@watchpoint/live';
import { useCallback, useEffect, useMemo, useState } from 'react';

import type { DrawItem } from './drawList.ts';
import { bucketSeconds, trendOf, type Sample, type Trend } from './series.ts';

/** The server's limit of one request (spec HIS §7.1). */
const perRequest = 100;

interface Line {
  readonly device: string;
  readonly property: string;
}

interface Batch {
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

/** The current number of a property; `undefined` when it is not current or not a number. */
function numberOf(device: DeviceStateView | undefined, path: string): number | undefined {
  const quality = device?.effectiveQuality(path);
  if (device === undefined || (quality !== 'good' && quality !== 'uncertain')) {
    return undefined;
  }
  const value = device.properties[path]?.value;
  return value?.k === 'int' || value?.k === 'dec' ? Number(value.v) : undefined;
}

/**
 * The trends of the sparklines (spec SYN §7.2): the history of one is asked for once, when it is first on the screen;
 * live values are appended after. After a lost connection the history is asked for again, since what was missed is in it.
 */
export function useTrends(
  items: readonly DrawItem[],
  devices: ReadonlyMap<string, DeviceStateView>,
  connected: boolean,
): { readonly trends: ReadonlyMap<string, Trend>; readonly show: (ids: readonly string[]) => void } {
  const api = useApiClient();
  const [batches, setBatches] = useState<readonly Batch[]>([]);
  const [epoch, setEpoch] = useState(0);
  const [clock, setClock] = useState(() => Date.now());
  // The live values of each line since its history was asked for: a cache of what was received, filled as it is drawn.
  const [live] = useState(() => new Map<string, Sample[]>());
  const lines = useMemo(
    () =>
      items.flatMap((item) =>
        item.trend !== undefined && item.device !== undefined && item.value !== undefined
          ? [{ id: item.id, device: item.device, property: item.value.property, ...item.trend }]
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

  /** The sparklines on the screen: the history of those not asked for yet is asked for. */
  const show = useCallback(
    (ids: readonly string[]) => {
      const shown = new Set(ids);
      setBatches((was) => {
        const asked = new Set(was.flatMap((b) => b.lines.map((l) => keyOf(l.device, l.property, b.minutes))));
        const fresh = new Map<number, Line[]>();
        for (const line of lines) {
          const key = keyOf(line.device, line.property, line.minutes);
          if (shown.has(line.id) && !asked.has(key)) {
            asked.add(key);
            fresh.set(line.minutes, [
              ...(fresh.get(line.minutes) ?? []),
              { device: line.device, property: line.property },
            ]);
          }
        }
        const more = [...fresh].flatMap(([minutes, wanted]) =>
          Array.from({ length: Math.ceil(wanted.length / perRequest) }, (_, i) => ({
            minutes,
            lines: wanted.slice(i * perRequest, (i + 1) * perRequest),
          })),
        );
        return more.length === 0 ? was : [...was, ...more];
      });
    },
    [lines],
  );

  const answers = useQueries({
    queries: batches.map((batch) => ({
      queryKey: ['synoptic-series', epoch, batch],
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

  const trends = useMemo(() => {
    const history = new Map<string, Sample[]>();
    answers.forEach((answer, i) => {
      for (const line of answer.data?.series ?? []) {
        if (line.points !== null) {
          history.set(
            keyOf(line.device, line.property, batches[i]?.minutes ?? 0),
            line.points.map((p) => ({ time: Date.parse(p.time), value: p.avg })),
          );
        }
      }
    });
    const now = Math.max(clock, ...answers.map((a) => a.at));
    const trends = new Map<string, Trend>();
    for (const line of lines) {
      const key = keyOf(line.device, line.property, line.minutes);
      const past = history.get(key);
      // A line the server does not give has no trend, whatever the live values say.
      if (!connected || past === undefined) {
        continue;
      }
      const bucket = bucketSeconds(line.minutes);
      const value = numberOf(devices.get(line.device), line.property);
      let samples = live.get(key) ?? [];
      if (value !== undefined) {
        const slot = (time: number) => Math.floor(time / (bucket * 1_000));
        samples = [...samples.filter((s) => slot(s.time) !== slot(now)), { time: now, value }].slice(-200);
        live.set(key, samples);
      }
      trends.set(line.id, trendOf(past, samples, { ...line, bucket, now }));
    }
    return trends;
  }, [answers, batches, lines, devices, connected, clock, live]);
  return { trends, show };
}
