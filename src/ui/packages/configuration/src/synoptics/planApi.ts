import { useQuery } from '@tanstack/react-query';
import type { ApiClient } from '@watchpoint/api-client';
import { useOperation } from '@watchpoint/operation';
import type { Text } from '@watchpoint/operation/synoptics';
import { useDrafts } from '../drafts/DraftProvider.tsx';
import type { ConfigObjectType, LiveDocument } from '../shared/objectTypes.ts';
import { planType, readPlanIn, smartType, type PlanRead } from './planStore.ts';

/** The symbols there are (spec SYN §6): of the types of devices, by name, and those the site keeps as files. */
export interface SymbolLibrary {
  readonly types: readonly string[];
  readonly site: readonly { readonly file: string; readonly name: string; readonly contentType: string }[];
  /** The smart symbols of the site, and how many published plans use each. */
  readonly smart: readonly { readonly id: string; readonly name: string; readonly plans: number }[];
  /** Whether the person may make, change and delete those. */
  readonly changesSmart: boolean;
}
export const symbolsKey = ['config', 'synoptics', 'symbols'];
export function useSymbols() {
  const { api } = useOperation();
  return useQuery({
    queryKey: symbolsKey,
    retry: false,
    queryFn: async () => (await api.send<SymbolLibrary>('GET', '/api/v1/synoptics/symbols')).body,
  });
}

/** A published plan in the list (spec SYN §5.2). */
export interface PlanSummary {
  readonly id: string;
  readonly kind: string;
  readonly name: Text;
  readonly location?: string | null;
}

export const planRoute = (id: string) => `/config/synoptics/${encodeURIComponent(id)}`;

/** What the caller may see of a published plan; the whole document is given only through a draft (spec SYN §5.2). */
const readPublished = async (api: ApiClient, id: string): Promise<LiveDocument> => {
  const { body } = await api.send<{ version: number; document: Record<string, unknown> }>(
    'GET',
    `/api/v1/synoptics/${encodeURIComponent(id)}`,
  );
  return { content: body.document, version: body.version };
};

export const planObjectType: ConfigObjectType = {
  type: planType,
  labelKey: 'config.synoptics.type',
  route: planRoute,
  read: readPublished,
  lockable: true,
  label: (content) => {
    const name = content?.['name'] as Text | undefined;
    return name === undefined ? undefined : (name['en'] ?? Object.values(name)[0]);
  },
};

/** A smart symbol of the site as it is published (spec SYN §10). */
export const readSymbol = async (api: ApiClient, id: string): Promise<LiveDocument> => {
  const { body } = await api.send<{ version: number; document: Record<string, unknown> }>(
    'GET',
    `/api/v1/synoptics/symbols/${encodeURIComponent(id)}`,
  );
  return { content: body.document, version: body.version };
};

/** It has no editor of its own: it is made on a plan. */
export const symbolObjectType: ConfigObjectType = {
  type: smartType,
  labelKey: 'config.synoptics.types.smartSymbolInstance',
  route: () => '/config/synoptics',
  read: readSymbol,
  ...(planObjectType.label === undefined ? {} : { label: planObjectType.label }),
};

/** The published plans the caller may open, every page. */
export function usePlans() {
  const { api } = useOperation();
  return useQuery({
    queryKey: ['config', 'synoptics'],
    queryFn: async () => {
      const plans: PlanSummary[] = [];
      let cursor: string | undefined;
      do {
        const { body } = await api.send<{ items: PlanSummary[]; nextCursor?: string | null }>(
          'GET',
          `/api/v1/synoptics?limit=200${cursor === undefined ? '' : `&cursor=${encodeURIComponent(cursor)}`}`,
        );
        plans.push(...body.items);
        cursor = body.nextCursor ?? undefined;
      } while (cursor !== undefined);
      return plans;
    },
  });
}

/** The plans the active draft holds, by id: a new one is in no other list, a renamed one has its new name. */
export function useDraftPlans() {
  const { api, draft } = useDrafts();
  const entries = (draft?.entries ?? []).filter((e) => e.ref.type === planType && e.operation !== 'delete');
  return useQuery({
    queryKey: ['config', 'synoptics', 'draft', draft?.id, entries.map((e) => `${e.entryId} ${e.updatedAt}`)],
    enabled: draft !== undefined && entries.length > 0,
    queryFn: async () => {
      const found = await Promise.all(entries.map((e) => api.getEntry(draft?.id ?? '', e.entryId)));
      return found.map((entry): PlanSummary => {
        const { kind, name, location } = (entry.content ?? {}) as Partial<PlanSummary>;
        return { id: entry.ref.id, kind: kind ?? 'plan', name: name ?? {}, location: location ?? null };
      });
    },
  });
}

/** Reads a plan for its editor: whole through the active draft, else what the caller sees of the published one. */
export function usePlanRead(id: string) {
  const { api, draftId } = useDrafts();
  const { api: client } = useOperation();
  return useQuery<PlanRead>({
    queryKey: ['config', 'synoptic', draftId ?? null, id],
    // Never an earlier reading first: work would begin on it.
    gcTime: 0,
    staleTime: Infinity,
    retry: false,
    refetchOnWindowFocus: false,
    queryFn: async () =>
      draftId === undefined
        ? { content: (await readPublished(client, id)).content, target: undefined }
        : readPlanIn(api, draftId, { type: planType, id }),
  });
}
