import { ApiError } from '@watchpoint/api-client';
import type { ConfigApi, Draft, EntryOperation, ObjectRef } from '../shared/configApi.ts';
import { openDocument, sameContent, type PlanDocument } from './document.ts';
import type { Stored } from './saver.ts';

export const planType = 'synoptics.document';
export const smartType = 'synoptics.smartSymbol';

/** A plan as it was read through a draft. */
export interface PlanRead {
  readonly content: unknown;
  /** Where it is written: `undefined` without an active draft, where it can only be looked at. */
  readonly target: Target | undefined;
}

/** Where a plan is written, and the version of the draft it was read with. */
export interface Target {
  readonly draftId: string;
  readonly version: number;
  readonly operation: EntryOperation;
  readonly baseVersion: number | null;
}

/** Reads a plan through a draft: the draft first, so that its version is never newer than the document. */
export async function readPlanIn(
  api: ConfigApi,
  draftId: string,
  ref: ObjectRef,
): Promise<PlanRead & { readonly target: Target }> {
  const draft = await api.getDraft(draftId);
  const object = await api.getObject(draftId, ref);
  const entry = draft.entries.find((e) => e.ref.type === ref.type && e.ref.id === ref.id);
  return {
    content: object.document?.content,
    target: {
      draftId,
      version: draft.version,
      operation: object.source === 'missing' ? 'create' : 'update',
      baseVersion: entry === undefined ? (object.liveVersion ?? null) : (entry.baseVersion ?? null),
    },
  };
}

const tries = 3;

/**
 * Writes a plan into its draft with the version it was read with, never with a newer one. When the draft moved on, the
 * plan is read again: with content that is ours the write goes on, with any other it is somebody else's work and nothing
 * is written.
 */
export async function writePlan(
  api: ConfigApi,
  ref: ObjectRef,
  target: Target,
  document: PlanDocument,
  known: readonly unknown[],
  onDraft: (draft: Draft) => void,
): Promise<{ readonly stored: Stored; readonly target: Target }> {
  let on = target;
  for (let left = tries; ; left -= 1) {
    try {
      const { draft } = await api.setEntry(
        { id: on.draftId, version: on.version },
        { ref, operation: on.operation, baseVersion: on.baseVersion, content: document },
      );
      onDraft(draft);
      return { stored: { kind: 'stored' }, target: { ...on, version: draft.version, operation: 'update' } };
    } catch (error) {
      if (!(error instanceof ApiError) || error.code !== 'common.version.conflict' || left === 0) {
        throw error;
      }
      const now = await readPlanIn(api, on.draftId, ref);
      const content = openDocument(now.content) ?? now.content;
      if (!known.some((own) => sameContent(own, content))) {
        return { stored: { kind: 'conflict', theirs: now.content }, target: on };
      }
      on = now.target;
    }
  }
}

/** Puts a plan with an id of its own into a draft, as the draft is now: it stands in nobody's way. */
export async function createPlan(api: ConfigApi, draftId: string, document: PlanDocument): Promise<Draft> {
  const { version } = await api.getDraft(draftId);
  const { draft } = await api.setEntry(
    { id: draftId, version },
    { ref: { type: planType, id: document.id }, operation: 'create', baseVersion: null, content: document },
  );
  return draft;
}

/** Writes a smart symbol of the site into a draft, over what is there now. */
export async function keepSymbol(api: ConfigApi, draftId: string, id: string, content: unknown): Promise<Draft> {
  const ref = { type: smartType, id };
  const { target } = await readPlanIn(api, draftId, ref);
  const { draft } = await api.setEntry(
    { id: draftId, version: target.version },
    { ref, operation: target.operation, baseVersion: target.baseVersion, content },
  );
  return draft;
}

/** Deletes a plan, or a smart symbol of the site, in a draft, as it is there now. */
export async function deletePlan(api: ConfigApi, draftId: string, id: string, type = planType): Promise<Draft> {
  const ref = { type, id };
  const { target } = await readPlanIn(api, draftId, ref);
  const { draft } = await api.setEntry(
    { id: draftId, version: target.version },
    { ref, operation: 'delete', baseVersion: target.baseVersion },
  );
  return draft;
}
