import { useQuery, useQueryClient } from '@tanstack/react-query';
import { ApiError } from '@watchpoint/api-client';
import { decodeJsonItem, useLiveSubscription } from '@watchpoint/live';
import { useOperation } from '@watchpoint/operation';
import { createContext, useCallback, useContext, useMemo, useRef, useState, type ReactNode } from 'react';
import { configApi, type ConfigApi, type Draft, type DraftSummary, type ObjectRef } from '../shared/configApi.ts';
import type { ConfigObjectType } from '../shared/objectTypes.ts';

/** A message of the configuration side (awaiting approval, published…), shown above the draft bar. */
export interface ConfigNotice {
  id: number;
  /** Translation key (namespace `app`). */
  key: string;
  args?: Record<string, unknown>;
  /** Route the notice links to. */
  link?: string;
  tone?: 'info' | 'success' | 'error';
}

/** A request to focus a field of an object's editor (validation panel → editor, UIF §6). */
export interface FocusRequest {
  ref: ObjectRef;
  path: string | undefined;
  nonce: number;
}

/** Counts of the active draft, from the draft itself or from the newer `drafts` topic summary (UIF §5.2). */
export interface DraftCounts {
  entries: number;
  errors: number;
  warnings: number;
}

export interface DraftsContextValue {
  api: ConfigApi;
  /** Id of the active draft; undefined = quick-edit mode (UIF §5.1). */
  draftId: string | undefined;
  /** The active draft once loaded. */
  draft: Draft | undefined;
  counts: DraftCounts | undefined;
  /** Makes a draft active (or none), remembered per user. */
  select(id: string | undefined): void;
  /** The active draft is published or discarded: none is active, and the name and look of the site are read again. */
  finish(): void;
  create(name: string): Promise<Draft>;
  /** Takes a newer copy of the active draft (answer of an entry change). */
  update(draft: Draft): void;
  reload(): Promise<void>;
  /**
   * An editor that saves by itself says how: asked before the draft is published, checked or left, so that the last
   * seconds of work are in it. Returns how to take it back.
   */
  savesBy(save: () => Promise<boolean>): () => void;
  /** Saves what such editors have not saved yet; false when that failed (the editor says why). */
  settle(): Promise<boolean>;
  objectTypes: readonly ConfigObjectType[];
  typeOf(type: string): ConfigObjectType | undefined;
  notices: readonly ConfigNotice[];
  notify(notice: Omit<ConfigNotice, 'id'>): void;
  dismiss(id: number): void;
  problemsOpen: boolean;
  setProblemsOpen(open: boolean): void;
  focus: FocusRequest | undefined;
  requestFocus(ref: ObjectRef, path: string | undefined): void;
}

const DraftsContext = createContext<DraftsContextValue | undefined>(undefined);

export function useDrafts(): DraftsContextValue {
  const value = useContext(DraftsContext);
  if (value === undefined) {
    throw new Error('DraftProvider is missing');
  }
  return value;
}

/** Storage key of the active draft of a user (platform storage, UIF §5.1). */
export const activeDraftKey = (userId: string) => `config.activeDraft.${userId}`;

export const draftQueryKey = (id: string | undefined) => ['config', 'draft', id] as const;

const finished = new Set(['published', 'discarded']);

/**
 * Holds the active draft of the configuration side (UIF §5.1): the choice persists per user; the draft follows the
 * `drafts` live topic (collaborators' changes, validation and publish results).
 */
export function DraftProvider(props: { objectTypes: readonly ConfigObjectType[]; children: ReactNode }) {
  const { api: client, platform, auth } = useOperation();
  const queryClient = useQueryClient();
  const api = useMemo(() => configApi(client), [client]);
  const userId = auth.session?.user?.id ?? 'anonymous';
  const [draftId, setDraftId] = useState<string | undefined>(
    () => platform.storage.get(activeDraftKey(userId)) ?? undefined,
  );
  const [summary, setSummary] = useState<DraftSummary | undefined>(undefined);
  const [notices, setNotices] = useState<ConfigNotice[]>([]);
  const [problemsOpen, setProblemsOpen] = useState(false);
  const [focus, setFocus] = useState<FocusRequest | undefined>(undefined);
  const counter = useRef(0);
  const savers = useRef(new Set<() => Promise<boolean>>());
  const savesBy = useCallback((save: () => Promise<boolean>) => {
    const all = savers.current;
    all.add(save);
    return () => {
      all.delete(save);
    };
  }, []);
  const settle = useCallback(
    async () => (await Promise.all([...savers.current].map((save) => save()))).every(Boolean),
    [],
  );

  const select = useCallback(
    (id: string | undefined) => {
      platform.storage.set(activeDraftKey(userId), id ?? '');
      setSummary(undefined);
      setDraftId(id === '' ? undefined : id);
    },
    [platform, userId],
  );

  const finish = useCallback(() => {
    void queryClient.invalidateQueries({ queryKey: ['/api/v1/system/info'] });
    select(undefined);
  }, [queryClient, select]);

  const query = useQuery<Draft, ApiError>({
    queryKey: draftQueryKey(draftId),
    queryFn: async () => {
      try {
        return await api.getDraft(draftId ?? '');
      } catch (error) {
        // A draft discarded or published meanwhile: back to quick-edit mode.
        if (error instanceof ApiError && error.status === 404) {
          select(undefined);
        }
        throw error;
      }
    },
    enabled: draftId !== undefined && draftId !== '',
  });
  const draft = draftId === undefined ? undefined : query.data;

  const update = useCallback(
    (next: Draft) => {
      queryClient.setQueryData(draftQueryKey(next.id), next);
    },
    [queryClient],
  );
  const reload = useCallback(async () => {
    await queryClient.invalidateQueries({ queryKey: draftQueryKey(draftId) });
  }, [queryClient, draftId]);

  const take = (item: DraftSummary) => {
    if (item.id !== draftId) {
      return;
    }
    setSummary(item);
    if (finished.has(item.status)) {
      finish();
      return;
    }
    const current = queryClient.getQueryData<Draft>(draftQueryKey(draftId));
    if (current === undefined || item.version > current.version) {
      void queryClient.invalidateQueries({ queryKey: draftQueryKey(draftId) });
    }
  };
  useLiveSubscription<DraftSummary, DraftSummary>('drafts', draftId === undefined ? undefined : { ids: [draftId] }, {
    decodeSnapshotItem: (raw) => decodeJsonItem<DraftSummary>(raw),
    decodeDeltaItem: (raw) => decodeJsonItem<DraftSummary>(raw),
    onSnapshot: (items) => {
      items.forEach(take);
    },
    onDelta: take,
    onResync: () => undefined,
  });

  const notify = useCallback((notice: Omit<ConfigNotice, 'id'>) => {
    counter.current += 1;
    const id = counter.current;
    setNotices((previous) => [...previous, { ...notice, id }]);
  }, []);
  const dismiss = useCallback((id: number) => {
    setNotices((previous) => previous.filter((notice) => notice.id !== id));
  }, []);

  const counts = useMemo<DraftCounts | undefined>(() => {
    if (draft === undefined) {
      return undefined;
    }
    if (summary !== undefined && summary.id === draft.id && summary.version > draft.version) {
      return { entries: summary.entryCount, errors: summary.errors, warnings: summary.warnings };
    }
    return { entries: draft.entries.length, errors: draft.errors, warnings: draft.warnings };
  }, [draft, summary]);

  const value = useMemo<DraftsContextValue>(
    () => ({
      api,
      draftId,
      draft,
      counts,
      select,
      finish,
      create: async (name) => {
        const created = await api.createDraft(name);
        update(created);
        select(created.id);
        return created;
      },
      update,
      reload,
      savesBy,
      settle,
      objectTypes: props.objectTypes,
      typeOf: (type) => props.objectTypes.find((candidate) => candidate.type === type),
      notices,
      notify,
      dismiss,
      problemsOpen,
      setProblemsOpen,
      focus,
      requestFocus: (ref, path) => {
        counter.current += 1;
        setFocus({ ref, path, nonce: counter.current });
      },
    }),
    [
      api,
      draftId,
      draft,
      counts,
      select,
      finish,
      update,
      reload,
      savesBy,
      settle,
      props.objectTypes,
      notices,
      notify,
      dismiss,
      problemsOpen,
      focus,
    ],
  );
  return <DraftsContext.Provider value={value}>{props.children}</DraftsContext.Provider>;
}

/** How an object appears in the active draft: created, updated, deleted, or not in it (UIF §5.1 draft dots). */
export function useDraftMark(ref: ObjectRef): 'create' | 'update' | 'delete' | undefined {
  const { draft } = useDrafts();
  return draft?.entries.find((entry) => entry.ref.type === ref.type && entry.ref.id === ref.id)?.operation;
}
