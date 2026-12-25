import { useQuery, useQueryClient } from '@tanstack/react-query';
import { ApiError } from '@watchpoint/api-client';
import { useOperation } from '@watchpoint/operation';
import { useCallback } from 'react';
import { draftRoute } from '../drafts/DraftBar.tsx';
import { useDrafts } from '../drafts/DraftProvider.tsx';
import type { EntryOperation, EntrySummary, Problem } from '../shared/configApi.ts';

/** An object as its editor reads it (UIF §5.1). */
export interface EditableObject {
  /** The document, undefined when the object does not exist (yet). */
  content: Record<string, unknown> | undefined;
  /** Where the document comes from: the active draft, live, or nowhere. */
  source: 'draft' | 'live' | 'missing';
  /** The live version the editor's changes are based on (`If-Match` of a quick edit, `baseVersion` of an entry). */
  baseVersion: number | undefined;
  /** The object's entry in the active draft. */
  entry: EntrySummary | undefined;
}

export const objectQueryKey = (draftId: string | undefined, type: string, id: string) =>
  ['config', 'object', draftId ?? null, type, id] as const;

/**
 * Reads an object for its editor: through the active draft (`GET /drafts/{id}/objects/{type}/{objectId}`) when there
 * is one, through the module endpoint otherwise (UIF §5.1).
 */
export function useDraftObject(type: string, id: string, options: { enabled?: boolean } = {}) {
  const { api, draft, draftId, typeOf } = useDrafts();
  const { api: client } = useOperation();
  return useQuery<EditableObject, ApiError>({
    queryKey: objectQueryKey(draftId, type, id),
    enabled: (options.enabled ?? true) && (draftId === undefined || draft !== undefined),
    queryFn: async () => {
      const entry = draft?.entries.find((candidate) => candidate.ref.type === type && candidate.ref.id === id);
      if (draft !== undefined) {
        const object = await api.getObject(draft.id, { type, id });
        const content = object.document?.content as Record<string, unknown> | undefined;
        const baseVersion =
          entry !== undefined
            ? (entry.baseVersion ?? undefined)
            : (object.liveVersion ?? object.document?.version ?? undefined);
        return { content, source: object.source, baseVersion, entry };
      }
      const objectType = typeOf(type);
      if (objectType === undefined) {
        throw new Error(`unknown configuration type ${type}`);
      }
      const live = await objectType.read(client, id);
      return { content: live.content, source: 'live', baseVersion: live.version, entry: undefined };
    },
  });
}

/** What saving an object did (UIF §5.1). */
export type SaveOutcome =
  /** Stored in the active draft; the problems of the draft for this object. */
  | { kind: 'draft'; problems: Problem[] }
  /** Quick edit published. */
  | { kind: 'saved' }
  /** Quick edit waiting for approval in a hidden draft. */
  | { kind: 'approval'; draftId: string | undefined }
  /** Someone changed the object meanwhile (stale `If-Match`: `409`/`412`). */
  | { kind: 'conflict' };

/**
 * Saves an object's document: into the active draft (`PUT /drafts/{id}/entries`, If-Match = draft version), or as a
 * quick edit through the module endpoint with `If-Match` = the row version (`202` = awaiting approval, UIF §5.1).
 */
export function useObjectSave(type: string, id: string) {
  const { api, draft, update, typeOf, notify } = useDrafts();
  const { api: client } = useOperation();
  const queryClient = useQueryClient();
  return useCallback(
    async (
      content: Record<string, unknown> | undefined,
      operation: EntryOperation,
      baseVersion: number | undefined,
    ): Promise<SaveOutcome> => {
      if (draft !== undefined) {
        const result = await api.setEntry(draft, {
          ref: { type, id },
          operation,
          baseVersion: baseVersion ?? null,
          ...(operation === 'delete' ? {} : { content }),
        });
        update(result.draft);
        await queryClient.invalidateQueries({ queryKey: objectQueryKey(draft.id, type, id) });
        return {
          kind: 'draft',
          problems: result.problems.filter((problem) => problem.object?.type === type && problem.object.id === id),
        };
      }
      const objectType = typeOf(type);
      if (objectType?.quickEdit === undefined || content === undefined || baseVersion === undefined) {
        throw new Error(`no quick edit for ${type}`);
      }
      try {
        const answer = await objectType.quickEdit(client, id, content, baseVersion);
        if (answer.status === 202) {
          const draftId = (answer.body as { draftId?: string } | undefined)?.draftId;
          notify({
            key: 'config.editor.awaitingApproval',
            tone: 'info',
            ...(draftId === undefined ? {} : { link: draftRoute(draftId) }),
          });
          return { kind: 'approval', draftId };
        }
        await queryClient.invalidateQueries({ queryKey: objectQueryKey(undefined, type, id) });
        return { kind: 'saved' };
      } catch (error) {
        if (error instanceof ApiError && (error.status === 409 || error.status === 412)) {
          return { kind: 'conflict' };
        }
        throw error;
      }
    },
    [api, draft, update, typeOf, notify, client, queryClient, type, id],
  );
}

/**
 * Saves an object's document in a new draft, which becomes the active one: for a change that only a draft can publish,
 * because the server wants a confirmation of who publishes it (CFG §7.1), which a quick edit cannot carry.
 */
export function useSaveInNewDraft(type: string, id: string) {
  const { api, create, update } = useDrafts();
  const queryClient = useQueryClient();
  return useCallback(
    async (
      name: string,
      content: Record<string, unknown>,
      operation: EntryOperation,
      baseVersion: number | undefined,
    ): Promise<Problem[]> => {
      const draft = await create(name);
      const result = await api.setEntry(draft, {
        ref: { type, id },
        operation,
        baseVersion: baseVersion ?? null,
        content,
      });
      update(result.draft);
      await queryClient.invalidateQueries({ queryKey: objectQueryKey(draft.id, type, id) });
      return result.problems.filter((problem) => problem.object?.type === type && problem.object.id === id);
    },
    [api, create, update, queryClient, type, id],
  );
}
