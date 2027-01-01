import { useInfiniteQuery, useMutation, useQuery, useQueryClient, type InfiniteData } from '@tanstack/react-query';
import type { ApiClient, ApiError } from '@watchpoint/api-client';
import { useApiClient, useApiMutation, useApiQuery } from '@watchpoint/api-client/react';
import { useCallback, useState } from 'react';
import { keptQuery } from '../shared/keptQuery.ts';
import type { Page } from '../shared/queries.ts';
import type {
  CalendarName,
  ExportFolder,
  FormatInfo,
  Parameters,
  Recipient,
  ReportFormat,
  ReportOutput,
  ReportRun,
  ReportSchedule,
  ReportTemplate,
  ScheduleFields,
} from './model.ts';

const templates = '/api/v1/report-templates';
const runs = '/api/v1/reports/runs';
const schedules = '/api/v1/report-schedules';

interface NamedItem {
  id: string;
  name: string;
}

interface List<T> {
  items: T[];
}

/** The reports the caller can run. */
export function useTemplates() {
  return keptQuery(useApiQuery<List<ReportTemplate>>(templates));
}

export function useTemplate(key: string) {
  return keptQuery(
    useApiQuery<ReportTemplate>(`${templates}/{key}`, { path: { key } }, { retry: false, enabled: key !== '' }),
  );
}

/** The formats of this node; PDF needs a browser there. */
export function useFormats() {
  return keptQuery(useApiQuery<List<FormatInfo>>('/api/v1/report-formats', undefined, { staleTime: 60_000 }));
}

export function useCalendarNames() {
  return keptQuery(useApiQuery<List<CalendarName>>('/api/v1/report-calendars', undefined, { staleTime: 60_000 }));
}

const isOpen = (run: ReportRun) => run.status === 'queued' || run.status === 'running';

/** The caller's reports, newest first; asked again while one is being made. */
export function useRuns() {
  const api = useApiClient();
  const list = useInfiniteQuery<Page<ReportRun>, ApiError, InfiniteData<Page<ReportRun>>, unknown[], string>({
    queryKey: [runs, 'list'],
    initialPageParam: '',
    queryFn: async ({ pageParam }) => {
      const get = api.GET as unknown as (p: string, init: unknown) => Promise<{ data: unknown }>;
      const query = { limit: 50, ...(pageParam === '' ? {} : { cursor: pageParam }) };
      return (await get(runs, { params: { query } })).data as Page<ReportRun>;
    },
    getNextPageParam: (last) => last.nextCursor ?? undefined,
    refetchInterval: (q) => (q.state.data?.pages.some((p) => p.items.some(isOpen)) === true ? 3000 : false),
  });
  const kept = keptQuery<InfiniteData<Page<ReportRun>>>(list);
  return {
    ...kept,
    // A list that was taken off the screen has no next page to offer.
    hasNextPage: kept.data !== undefined && list.hasNextPage,
    isFetchingNextPage: list.isFetchingNextPage,
    fetchNextPage: list.fetchNextPage,
  };
}

export function useRun(id: string) {
  return keptQuery(
    useApiQuery<ReportRun>(
      `${runs}/{id}`,
      { path: { id } },
      { retry: false, refetchInterval: (q) => (q.state.data !== undefined && isOpen(q.state.data) ? 2000 : false) },
    ),
  );
}

export interface ReportRequest {
  template: string;
  parameters: Parameters;
}

/** `POST /reports/preview`: the document, tables cut at 200 rows. */
export function usePreview() {
  return useApiMutation<{ html: string }>('POST', '/api/v1/reports/preview');
}

interface RunJob {
  jobId: string;
  status: 'running' | 'succeeded' | 'failed' | 'cancelled';
  progress: number;
  result?: { run: string } | null;
  error?: { code: string; args?: Record<string, unknown> } | null;
}

/** Makes the files of a report: the job until it ends (API §5.6). */
export function useMakeReport() {
  const client = useQueryClient();
  const start = useApiMutation<RunJob>('POST', runs, {
    onSuccess: () => client.invalidateQueries({ queryKey: [runs] }),
  });
  const id = start.data?.jobId;
  const job = useApiQuery<RunJob>(
    '/api/v1/jobs/{id}',
    { path: { id } },
    {
      enabled: id !== undefined,
      refetchInterval: (q) => (q.state.data === undefined || q.state.data.status === 'running' ? 1000 : false),
    },
  );
  return { start, job: id === undefined ? undefined : (job.data ?? start.data) };
}

/** Fetches a file of a report with the caller's token and hands it to the browser as a download. */
export function useDownload() {
  const api = useApiClient();
  const [error, setError] = useState<ApiError>();
  const download = useCallback(
    async (output: ReportOutput) => {
      setError(undefined);
      try {
        const get = api.GET as unknown as (p: string, init: unknown) => Promise<{ data: unknown }>;
        const { data } = await get('/api/v1/files/{id}/content', {
          params: { path: { id: output.fileId } },
          parseAs: 'blob',
        });
        const url = URL.createObjectURL(data as Blob);
        const link = document.createElement('a');
        link.href = url;
        link.download = output.name;
        link.click();
        setTimeout(() => URL.revokeObjectURL(url), 60_000);
      } catch (failure) {
        setError(failure as ApiError);
      }
    },
    [api],
  );
  return { download, error };
}

export function useSchedules(all: boolean) {
  return keptQuery(useApiQuery<List<ReportSchedule>>(schedules, all ? { query: { all: true } } : undefined));
}

export function useSchedule(id: string) {
  return keptQuery(
    useApiQuery<ReportSchedule>(`${schedules}/{id}`, { path: { id } }, { retry: false, enabled: id !== '' }),
  );
}

export function useScheduleRuns(id: string) {
  return keptQuery(
    useApiQuery<List<ReportRun>>(
      `${schedules}/{id}/runs`,
      { path: { id } },
      {
        retry: false,
        refetchInterval: (q) => (q.state.data?.items.some(isOpen) === true ? 3000 : false),
      },
    ),
  );
}

type Send = (path: string, init: unknown) => Promise<{ data: unknown }>;

/** A change of the schedules; every list of them is read again after it. */
function useScheduleChange<TVariables, TData>(change: (api: ApiClient, variables: TVariables) => Promise<TData>) {
  const api = useApiClient();
  const client = useQueryClient();
  return useMutation<TData, ApiError, TVariables>({
    mutationFn: (variables) => change(api, variables),
    onSettled: () =>
      client.invalidateQueries({
        predicate: ({ queryKey }) => typeof queryKey[0] === 'string' && queryKey[0].startsWith(schedules),
      }),
  });
}

/** Creates a schedule, or replaces the version that was read. */
export function useSaveSchedule() {
  return useScheduleChange(
    async (api, { fields, before }: { fields: ScheduleFields; before?: ReportSchedule | undefined }) => {
      const answer =
        before === undefined
          ? await (api.POST as unknown as Send)(schedules, { body: fields })
          : await (api.PUT as unknown as Send)(`${schedules}/{id}`, {
              params: { path: { id: before.id } },
              headers: { 'If-Match': `"${before.version}"` },
              body: fields,
            });
      return answer.data as ReportSchedule;
    },
  );
}

export function useDeleteSchedule() {
  return useScheduleChange((api, id: string) =>
    (api.DELETE as unknown as Send)(`${schedules}/{id}`, { params: { path: { id } } }),
  );
}

export function useRunNow() {
  return useScheduleChange((api, id: string) =>
    (api.POST as unknown as Send)(`${schedules}/{id}/run-now`, { params: { path: { id } } }),
  );
}

/** The folders a schedule can write to. */
export function useExportFolders(enabled: boolean) {
  return keptQuery(useApiQuery<List<ExportFolder>>(`${schedules}/folders`, undefined, { enabled }));
}

/** The people a schedule can be for, by a part of their name. */
export function useRecipientSearch(text: string, enabled: boolean) {
  return keptQuery(
    useApiQuery<Page<Recipient>>(
      `${schedules}/recipients`,
      { query: { ...(text.trim() === '' ? {} : { text: text.trim() }), limit: 20 } },
      { enabled },
    ),
  );
}

/** The most ids one request may name. */
const mostIds = 100;

/** The entries of a list with these ids, however many there are: asked for in blocks. */
function useNamesOf<T>(path: string, ids: readonly string[], enabled: boolean) {
  const api = useApiClient();
  const wanted = [...new Set(ids)].sort();
  return keptQuery(
    useQuery<{ items: T[] }, ApiError>({
      queryKey: [path, 'names', wanted],
      queryFn: async () => {
        const blocks = Array.from({ length: Math.ceil(wanted.length / mostIds) }, (_, at) =>
          wanted.slice(at * mostIds, (at + 1) * mostIds),
        );
        const pages = await Promise.all(
          blocks.map((block) => {
            const query = new URLSearchParams([...block.map((id) => ['id', id]), ['limit', String(mostIds)]]);
            return api.request('GET', `${path}?${query.toString()}`) as Promise<Page<T>>;
          }),
        );
        return { items: pages.flatMap((page) => page.items) };
      },
      enabled: enabled && wanted.length > 0,
      staleTime: 60_000,
    }),
  );
}

/** The names of the people of a schedule; who is not there any more has none. */
export function useRecipientNames(ids: readonly string[], enabled: boolean) {
  return useNamesOf<Recipient>(`${schedules}/recipients`, ids, enabled);
}

const people = { users: '/api/v1/report-people', userGroups: '/api/v1/report-people/groups' } as const;

/** The users or groups a report can be about, by a part of the name (`reports.operators`). */
export function usePeopleSearch(kind: keyof typeof people, text: string, enabled: boolean) {
  return keptQuery(
    useApiQuery<Page<NamedItem>>(
      people[kind],
      { query: { ...(text.trim() === '' ? {} : { text: text.trim() }), limit: 20 } },
      { enabled },
    ),
  );
}

/** The names of the chosen ones; who is not there any more has none. */
export function usePeopleNames(kind: keyof typeof people, ids: readonly string[], enabled: boolean) {
  return useNamesOf<NamedItem>(people[kind], ids, enabled);
}

export type { ReportFormat };
