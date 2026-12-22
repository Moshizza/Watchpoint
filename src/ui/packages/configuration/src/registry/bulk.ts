import { useQueryClient } from '@tanstack/react-query';
import { ApiError } from '@watchpoint/api-client';
import { useCallback } from 'react';
import { useDrafts } from '../drafts/DraftProvider.tsx';
import type { Draft, EntryOperation, ObjectRef } from '../shared/configApi.ts';

/** Most objects one bulk operation may change (UIF §8 BulkEditDialog). */
export const bulkLimit = 5000;

/** One object a bulk operation changes. */
export interface BulkChange {
  ref: ObjectRef;
  operation: EntryOperation;
  /** Live version the change is based on. */
  baseVersion: number | null;
  content?: Record<string, unknown>;
}

/** What a bulk operation did. */
export interface BulkOutcome {
  done: number;
  failed: { ref: ObjectRef; error: unknown }[];
  /** Quick edits now awaiting approval in hidden drafts (`202`). */
  awaitingApproval: number;
  cancelled: boolean;
}

/** Progress callback: `done` of `total` changes sent. */
export type BulkProgress = (done: number, total: number) => void;

/**
 * Sends changes one by one (UIF §8): as entries of the active draft (each `PUT` carries the draft version the previous
 * answer gave), or, without a draft, through `quickEdit` (a hidden draft when the type needs approval). Stops early
 * when `signal` is aborted; the changes already sent stay.
 */
export function useBulkEntries() {
  const { api, draft, update, typeOf } = useDrafts();
  const queryClient = useQueryClient();
  const run = useCallback(
    async (
      changes: readonly BulkChange[],
      quickEdit: ((change: BulkChange) => Promise<{ status: number }>) | undefined,
      onProgress: BulkProgress,
      signal?: AbortSignal,
    ): Promise<BulkOutcome> => {
      const outcome: BulkOutcome = { done: 0, failed: [], awaitingApproval: 0, cancelled: false };
      let current: Pick<Draft, 'id' | 'version'> | undefined = draft;
      let latest: Draft | undefined;
      onProgress(0, changes.length);
      for (const change of changes) {
        if (signal?.aborted === true) {
          outcome.cancelled = true;
          break;
        }
        try {
          if (current !== undefined) {
            const result = await api.setEntry(current, {
              ref: change.ref,
              operation: change.operation,
              baseVersion: change.baseVersion,
              ...(change.operation === 'delete' ? {} : { content: change.content }),
            });
            latest = result.draft;
            current = result.draft;
          } else if (quickEdit !== undefined && typeOf(change.ref.type) !== undefined) {
            const answer = await quickEdit(change);
            if (answer.status === 202) {
              outcome.awaitingApproval += 1;
            }
          } else {
            throw new Error(`no draft and no quick edit for ${change.ref.type}`);
          }
          outcome.done += 1;
        } catch (error) {
          outcome.failed.push({ ref: change.ref, error });
          // A stale draft version stops the run: the next entries would fail the same way.
          if (error instanceof ApiError && error.status === 412) {
            break;
          }
        }
        onProgress(outcome.done + outcome.failed.length, changes.length);
      }
      if (latest !== undefined) {
        update(latest);
      }
      await queryClient.invalidateQueries({ queryKey: ['registry'] });
      await queryClient.invalidateQueries({ queryKey: ['config', 'object'] });
      return outcome;
    },
    [api, draft, update, typeOf, queryClient],
  );
  return { run, inDraft: draft !== undefined };
}
