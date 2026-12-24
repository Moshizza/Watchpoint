import { useQuery, useQueryClient } from '@tanstack/react-query';
import { useLiveCollection } from '@watchpoint/live';
import { useEffect, useMemo } from 'react';
import type {
  ConnectionRecord,
  ConnectionState,
  ConnectionStatusRecord,
  JobRecord,
  JobStatus,
} from './integrationsApi.ts';
import { integrationKeys, useIntegrationsApi } from './queries.ts';

/** An item of the `connections` topic (IRT §10): the status without the reason's arguments and the counters. */
export interface LiveConnection {
  id: string;
  state: ConnectionState;
  reasonKey: string | null;
  since: string;
  restartCount: number;
  lastConnectedAt: string | null;
}

/** An item of the `jobs` topic (API §8.5). */
export interface LiveJob {
  id: string;
  status: JobStatus;
  progress: number;
  progressMessageKey: string | null;
  errorCode: string | null;
}

/** A `DateTimeOffset` arrives as `[instant, offsetMinutes]`. */
function isoOf(value: unknown): string | null {
  const instant: unknown = Array.isArray(value) ? value[0] : value;
  return instant instanceof Date ? instant.toISOString() : null;
}

const textOf = (value: unknown): string | null => (typeof value === 'string' ? value : null);
const numberOf = (value: unknown): number =>
  typeof value === 'number' || typeof value === 'bigint' ? Number(value) : 0;

/** Decodes a positional item of the `connections` topic (`ConnectionStatusItem`). */
export const decodeConnection = (raw: readonly unknown[]): LiveConnection => ({
  id: textOf(raw[0]) ?? '',
  state: (textOf(raw[1]) ?? 'configured') as ConnectionState,
  reasonKey: textOf(raw[2]),
  since: isoOf(raw[3]) ?? '',
  restartCount: numberOf(raw[4]),
  lastConnectedAt: isoOf(raw[5]),
});

/** Decodes a positional item of the `jobs` topic (`JobStatusDto`). */
export const decodeJob = (raw: readonly unknown[]): LiveJob => ({
  id: textOf(raw[0]) ?? '',
  status: (textOf(raw[2]) ?? 'running') as JobStatus,
  progress: numberOf(raw[3]),
  progressMessageKey: textOf(raw[4]),
  errorCode: textOf(raw[5]),
});

/** The live statuses of every connection by id (topic `connections`); a change also refreshes what REST gave. */
export function useLiveConnections(enabled = true): {
  statuses: ReadonlyMap<string, LiveConnection>;
  accessEnded: boolean;
} {
  const queryClient = useQueryClient();
  const { items, accessEnded = false } = useLiveCollection<LiveConnection>('connections', enabled ? {} : undefined, {
    key: (item) => item.id,
    decode: decodeConnection,
  });
  // The topic carries neither the reason's arguments nor the counters.
  const states = [...items.values()].map((item) => `${item.id}:${item.state}:${item.since}`).join(',');
  useEffect(() => {
    if (states !== '') {
      void queryClient.invalidateQueries({ queryKey: integrationKeys.connections });
    }
  }, [states, queryClient]);
  return { statuses: items, accessEnded };
}

/** The status to show: the live one over REST's, whose reason arguments and counters it keeps when they still apply. */
export function statusOf(connection: ConnectionRecord, live: LiveConnection | undefined): ConnectionStatusRecord {
  const { status } = connection;
  if (live === undefined || Date.parse(live.since) < Date.parse(status.since)) {
    return status;
  }
  return {
    ...status,
    state: live.state,
    since: live.since,
    restartCount: live.restartCount,
    lastConnectedAt: live.lastConnectedAt,
    reason:
      live.reasonKey === null
        ? null
        : status.reason?.key === live.reasonKey
          ? status.reason
          : { key: live.reasonKey, args: {} },
  };
}

/** How often a job is read while it runs: the live topic is the fast path, this one survives a lost connection. */
const jobPollMs = 3000;

/** A job followed until it ends: progress from the `jobs` topic, the result from `GET /jobs/{id}`. */
export function useJob(jobId: string | undefined): JobRecord | undefined {
  const integrations = useIntegrationsApi();
  const filter = useMemo(() => (jobId === undefined ? undefined : { ids: [jobId] }), [jobId]);
  const { items } = useLiveCollection<LiveJob>('jobs', filter, { key: (item) => item.id, decode: decodeJob });
  const live = jobId === undefined ? undefined : items.get(jobId);
  const query = useQuery({
    queryKey: integrationKeys.job(jobId ?? ''),
    enabled: jobId !== undefined,
    queryFn: () => integrations.job(jobId ?? ''),
    refetchInterval: ({ state }) => (state.data === undefined || state.data.status === 'running' ? jobPollMs : false),
  });
  const { refetch } = query;
  const ended = live !== undefined && live.status !== 'running';
  useEffect(() => {
    if (ended) {
      void refetch();
    }
  }, [ended, refetch]);
  const job = query.data;
  if (job === undefined || job.status !== 'running' || live === undefined) {
    return job;
  }
  return {
    ...job,
    progress: Math.max(job.progress, live.progress),
    progressMessageKey: live.progressMessageKey ?? job.progressMessageKey,
  };
}
