import { useQuery } from '@tanstack/react-query';
import type { ApiClient } from '@watchpoint/api-client';
import { useOperation } from '@watchpoint/operation';
import type { Text } from '@watchpoint/operation/synoptics';
import { useDrafts } from '../drafts/DraftProvider.tsx';
import type { ConfigObjectType, LiveDocument } from '../shared/objectTypes.ts';
import { planType, readPlanIn, type PlanRead } from './planStore.ts';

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
