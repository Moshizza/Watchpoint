import { ApiError, type ApiAnswer, type ApiClient } from '@watchpoint/api-client';

/** User content with optional translations (spec K §8.2). */
export interface LocalizedName {
  default: string;
  translations: Record<string, string>;
}

/** A configurable object (CFG §4). */
export interface ObjectRef {
  type: string;
  id: string;
}

/** One JSON Patch operation (RFC 6902) of a fix suggestion. */
export interface PatchOperation {
  op: 'add' | 'remove' | 'replace';
  path: string;
  value?: unknown;
}

export interface Fix {
  code: string;
  args: Record<string, unknown>;
  /** Null when the fix is manual. */
  patch?: PatchOperation[] | null;
}

/** A validation problem of a draft (CFG §5); `path` is a JSON pointer into the object's document. */
export interface Problem {
  severity: 'error' | 'warning';
  code: string;
  args: Record<string, unknown>;
  object?: ObjectRef | null;
  path?: string | null;
  fixes: Fix[];
}

export type EntryOperation = 'create' | 'update' | 'delete';
export type DraftStatus =
  'open' | 'awaitingApproval' | 'scheduled' | 'publishing' | 'published' | 'discarded' | 'failed';

export interface EntrySummary {
  entryId: string;
  ref: ObjectRef;
  operation: EntryOperation;
  baseVersion?: number | null;
  updatedAt: string;
}

export interface Entry extends EntrySummary {
  content?: unknown;
}

export interface Draft {
  id: string;
  name: LocalizedName;
  owner: string;
  collaborators: string[];
  status: DraftStatus;
  entries: EntrySummary[];
  problems: Problem[];
  errors: number;
  warnings: number;
  createdAt: string;
  updatedAt: string;
  publishAt?: string | null;
  approval?: { requestedBy: string; requestedAt: string } | null;
  version: number;
}

/** A draft as the list and the `drafts` live topic give it (CFG §6.1). */
export interface DraftSummary {
  id: string;
  name: LocalizedName;
  owner: string;
  status: DraftStatus;
  entryCount: number;
  errors: number;
  warnings: number;
  updatedAt: string;
  version: number;
}

export interface EntryResult {
  draft: Draft;
  entry?: Entry | null;
  problems: Problem[];
}

export interface DraftObject {
  source: 'missing' | 'draft' | 'live';
  document?: { ref: ObjectRef; version: number; content: unknown } | null;
  liveVersion?: number | null;
}

/** Names of objects by id, as far as the reader may see them; `deleted` for the last name of one that is gone (CFG §7.5). */
export type ObjectNames = Readonly<Record<string, { name: string; deleted: boolean }>>;

export interface DiffChange {
  path: string;
  before?: unknown;
  after?: unknown;
}

export interface DraftDiffEntry {
  entryId: string;
  ref: ObjectRef;
  operation: EntryOperation;
  baseVersion?: number | null;
  liveVersion?: number | null;
  changedMeanwhile: boolean;
  changes: DiffChange[];
}

/** The changes of a draft the reader may see, and how many an approver may not (CFG §6.1). */
export interface DraftDiff {
  items: DraftDiffEntry[];
  hiddenEntries?: number;
  names?: ObjectNames;
}

export interface VersionInfo {
  version: number;
  publishedAt: string;
  author: string;
  /** The author's name, null when their account is gone. */
  authorName?: string | null;
  comment?: string | null;
  draft: string;
  /** Entry counts by object type. */
  summary: Record<string, number>;
}

export interface VersionDetail {
  version: VersionInfo;
  diff: { ref: ObjectRef; operation: EntryOperation; changes: DiffChange[] }[];
  names?: ObjectNames;
}

export interface PublishOutcome {
  status: DraftStatus;
  version?: number | null;
}

export interface Rebase {
  merged: unknown;
  conflicts: string[];
  liveVersion?: number | null;
  draft: Draft;
  base?: unknown;
  live?: unknown;
  mine?: unknown;
  names?: ObjectNames;
}

export interface SoftLock {
  id: string;
  ref: ObjectRef;
  user: string;
  /** The holder's name, null when their account is gone. */
  userName?: string | null;
  acquiredAt: string;
  expiresAt: string;
}

/** `202` of a long validation (API §5.6). */
export interface JobAccepted {
  jobId: string;
  status: string;
}

/** What `POST /drafts/{id}/discovered` did: how many devices went in, and why the others did not (CFG §6.1). */
export interface DiscoveredAdded {
  draft: Draft;
  added: number;
  refused: { nativeId: string; code: string; args: Record<string, unknown> }[];
}

/** Publish settings shown by the publish dialog (UIF §5.4). */
export interface ConfigSettings {
  publishCommentRequired: boolean;
  approvalRequiredFor: string[];
}

/** The server wants who publishes to confirm their identity first (CFG §7.1), or refused the confirmation. */
export const stepUpRequired = (error: unknown): boolean =>
  error instanceof ApiError && error.code === 'identity.stepup.required';
export const stepUpInvalid = (error: unknown): boolean =>
  error instanceof ApiError && error.code === 'identity.stepup.invalid';

export const ifMatch = (version: number) => ({ 'If-Match': `"${version}"` });

const enc = encodeURIComponent;

/** The configuration REST API (CFG §6.1, T3.02d) over the generic client. */
export function configApi(api: ApiClient) {
  const call = async <T>(method: string, path: string, init?: Parameters<ApiClient['send']>[2]): Promise<T> =>
    (await api.send<T>(method, path, init)).body;
  const drafts = '/api/v1/drafts';
  return {
    listDrafts: () => call<{ items: DraftSummary[] }>('GET', `${drafts}?mine=true`),
    /** Every draft the caller sees, including those awaiting the caller's approval. */
    listVisibleDrafts: () => call<{ items: DraftSummary[] }>('GET', drafts),
    createDraft: (name: string) => call<Draft>('POST', drafts, { body: { name } }),
    getDraft: (id: string) => call<Draft>('GET', `${drafts}/${enc(id)}`),
    discardDraft: (id: string) => call<undefined>('DELETE', `${drafts}/${enc(id)}`),
    setEntry: (
      draft: Pick<Draft, 'id' | 'version'>,
      body: { ref: ObjectRef; operation: EntryOperation; baseVersion?: number | null; content?: unknown },
    ) => call<EntryResult>('PUT', `${drafts}/${enc(draft.id)}/entries`, { body, headers: ifMatch(draft.version) }),
    /** Puts discovered devices of a connection into the draft, at most 500 at once. */
    addDiscovered: (
      draft: Pick<Draft, 'id' | 'version'>,
      body: {
        connectionId: string;
        nativeIds: string[];
        overrides: Record<string, { locationId?: string; tags?: string[] }>;
        defaultLocation: string;
      },
    ) =>
      call<DiscoveredAdded>('POST', `${drafts}/${enc(draft.id)}/discovered`, {
        body,
        headers: ifMatch(draft.version),
      }),
    getEntry: (draftId: string, entryId: string) =>
      call<Entry>('GET', `${drafts}/${enc(draftId)}/entries/${enc(entryId)}`),
    removeEntry: (draft: Pick<Draft, 'id' | 'version'>, entryId: string) =>
      call<Draft>('DELETE', `${drafts}/${enc(draft.id)}/entries/${enc(entryId)}`, { headers: ifMatch(draft.version) }),
    rebase: (draft: Pick<Draft, 'id' | 'version'>, entryId: string, resolved?: unknown) =>
      call<Rebase>('POST', `${drafts}/${enc(draft.id)}/entries/${enc(entryId)}/rebase`, {
        body: resolved === undefined ? {} : { resolved },
        headers: ifMatch(draft.version),
      }),
    getObject: (draftId: string, ref: ObjectRef) =>
      call<DraftObject>('GET', `${drafts}/${enc(draftId)}/objects/${enc(ref.type)}/${enc(ref.id)}`),
    diff: (draftId: string) => call<DraftDiff>('GET', `${drafts}/${enc(draftId)}/diff`),
    validate: (draftId: string): Promise<ApiAnswer<Draft | JobAccepted>> =>
      api.send<Draft | JobAccepted>('POST', `${drafts}/${enc(draftId)}/validate`),
    publish: (
      draft: Pick<Draft, 'id' | 'version'>,
      body: { comment?: string; publishAt?: string; stepUpToken?: string },
    ) => call<PublishOutcome>('POST', `${drafts}/${enc(draft.id)}/publish`, { body, headers: ifMatch(draft.version) }),
    approve: (draftId: string) => call<PublishOutcome>('POST', `${drafts}/${enc(draftId)}/approve`),
    reject: (draftId: string, reason: string) =>
      call<undefined>('POST', `${drafts}/${enc(draftId)}/reject`, { body: { reason } }),
    settings: () => call<ConfigSettings>('GET', '/api/v1/config/settings'),
    /** Published versions, optionally those touching one object (`type`, `objectId`). */
    listVersions: (filter: { type?: string; objectId?: string; cursor?: string } = {}) => {
      const query = new URLSearchParams(
        Object.entries(filter).filter((pair): pair is [string, string] => pair[1] !== undefined),
      );
      const search = query.toString();
      return call<{ items: VersionInfo[]; nextCursor?: string | null }>(
        'GET',
        `/api/v1/config/versions${search === '' ? '' : `?${search}`}`,
      );
    },
    getVersion: (version: number) => call<VersionDetail>('GET', `/api/v1/config/versions/${version}`),
    rollback: (version: number) => call<Draft>('POST', `/api/v1/config/versions/${version}/rollback`, { body: {} }),
    findLock: (ref: ObjectRef) =>
      call<SoftLock | undefined>('GET', `/api/v1/config/locks/${enc(ref.type)}/${enc(ref.id)}`),
    acquireLock: (ref: ObjectRef) => call<SoftLock>('POST', `/api/v1/config/locks/${enc(ref.type)}/${enc(ref.id)}`),
    renewLock: (lockId: string) => call<SoftLock>('POST', `/api/v1/config/locks/${enc(lockId)}/renew`),
    /** `closing`: the page goes away, the request does not go with it. */
    releaseLock: (lockId: string, closing = false) =>
      call<undefined>('DELETE', `/api/v1/config/locks/${enc(lockId)}`, { keepalive: closing }),
    breakLock: (ref: ObjectRef, reason: string) =>
      call<undefined>('POST', `/api/v1/config/locks/${enc(ref.type)}/${enc(ref.id)}/break`, { body: { reason } }),
  };
}

export type ConfigApi = ReturnType<typeof configApi>;

/** The text of a localized name in the current culture. */
export function nameText(name: LocalizedName | undefined, culture: string): string {
  if (name === undefined) {
    return '';
  }
  const language = culture.split('-')[0] ?? culture;
  // A document may leave them out: only its default text is required.
  const translations = name.translations as Record<string, string> | undefined;
  return translations?.[culture] ?? translations?.[language] ?? name.default;
}
