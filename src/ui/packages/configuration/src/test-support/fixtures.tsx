import { useT } from '@watchpoint/i18n';
import { TabLink } from '@watchpoint/operation';
import { renderOperation, tokens, type Handler, type HarnessOptions } from '@watchpoint/operation/testing';
import { useParams } from 'react-router';
import { configurationExtension, createConfigurationExtension } from '../app/ConfigurationApp.tsx';
import { DraftLabel } from '../drafts/DraftMark.tsx';
import { ObjectEditor } from '../forms/ObjectEditor.tsx';
import { ifMatch, type Draft, type DraftSummary, type EntrySummary, type Problem } from '../shared/configApi.ts';
import type { ConfigObjectType, ObjectSchema } from '../shared/objectTypes.ts';

export const locationType = 'registry.location';

export const locationSchema: ObjectSchema = {
  type: 'object',
  required: ['name'],
  properties: {
    name: { type: 'string', title: 'Name', minLength: 2 },
    kind: { type: 'string', title: 'Kind', enum: ['room', 'zone'], 'x-wp-ui': { group: 'details' } },
    capacity: { type: 'integer', title: 'Capacity', minimum: 1, 'x-wp-ui': { group: 'details', advanced: true } },
    password: { type: 'string', title: 'Password', 'x-wp-ui': { group: 'details', secret: true } },
  },
  'x-wp-ui': { groups: [{ id: 'details', title: 'Details' }] },
};

/** A configurable type for the tests: locations through `/api/v1/locations/{id}` (read, PATCH quick edit). */
export const locations: ConfigObjectType = {
  type: locationType,
  labelKey: 'config.sections.locations',
  route: (id) => `/config/locations/${id}`,
  read: async (api, id) =>
    (await api.send<{ content: Record<string, unknown>; version: number }>('GET', `/api/v1/locations/${id}`)).body,
  quickEdit: (api, id, content, version) =>
    api.send('PATCH', `/api/v1/locations/${id}`, { body: content, headers: ifMatch(version) }),
  schema: locationSchema,
  lockable: true,
};

function LocationEditor() {
  const params = useParams();
  const t = useT('app');
  // As in most editors of the product, the page stays when the address changes to another object.
  return (
    <ObjectEditor
      objectType={locations}
      id={params['id'] ?? ''}
      title={t('config.sections.locations')}
      actions={
        <span data-testid="next-object">
          <TabLink to="/config/locations/l2">{t('config.sections.locations')}</TabLink>
        </span>
      }
    />
  );
}

function MarksList() {
  return (
    <ul data-testid="marks">
      {['l1', 'l2', 'l3'].map((id) => (
        <li key={id} data-testid={`mark-${id}`}>
          <DraftLabel objectRef={{ type: locationType, id }}>{`Location ${id}`}</DraftLabel>
        </li>
      ))}
    </ul>
  );
}

export const testExtension = createConfigurationExtension({
  objectTypes: [locations],
  routes: [
    { path: 'config/locations/:id', element: <LocationEditor /> },
    { path: 'config/marks', element: <MarksList /> },
  ],
});

export const name = (text: string) => ({ default: text, translations: {} });

export function entry(id: string, operation: EntrySummary['operation'] = 'update', baseVersion = 3): EntrySummary {
  return {
    entryId: `e-${id}`,
    ref: { type: locationType, id },
    operation,
    baseVersion,
    updatedAt: '2026-12-17T10:00:00Z',
  };
}

export function problemOf(
  id: string | undefined,
  path: string | undefined,
  severity: Problem['severity'] = 'error',
  code = 'common.value.required',
  extra: Partial<Problem> = {},
): Problem {
  return {
    severity,
    code,
    args: {},
    object: id === undefined ? null : { type: locationType, id },
    path: path ?? null,
    fixes: [],
    ...extra,
  };
}

export function draftOf(overrides: Partial<Draft> = {}): Draft {
  const problems = overrides.problems ?? [];
  return {
    id: 'd1',
    name: name('Lobby rework'),
    owner: 'user-1',
    collaborators: [],
    status: 'open',
    entries: [],
    problems,
    errors: problems.filter((p) => p.severity === 'error').length,
    warnings: problems.filter((p) => p.severity === 'warning').length,
    createdAt: '2026-12-17T09:00:00Z',
    updatedAt: '2026-12-17T10:00:00Z',
    publishAt: null,
    approval: null,
    version: 4,
    ...overrides,
  };
}

export const summaryOf = (draft: Draft): DraftSummary => ({
  id: draft.id,
  name: draft.name,
  owner: draft.owner,
  status: draft.status,
  entryCount: draft.entries.length,
  errors: draft.errors,
  warnings: draft.warnings,
  updatedAt: draft.updatedAt,
  version: draft.version,
});

export const editPermissions = ['config.registry.view', 'config.registry.edit'];

export interface ConfigOptions extends HarnessOptions {
  permissions?: string[];
  /** The active draft (stored for `user-1` and served). */
  draft?: Draft;
  /** Live documents of locations by id. */
  live?: Record<string, { content: Record<string, unknown>; version: number }>;
  timeZone?: string;
  /** Whether the signed-in `user-1` is an administrator (the sign-in answer's `user.administrator`); default true. */
  administrator?: boolean;
  /** The real configuration side (registry types and editors, T3.12) instead of the test location type. */
  registry?: boolean;
}

/** Renders the shell with the configuration side, a fake drafts API and the test location type. */
export function renderConfig(options: ConfigOptions = {}) {
  const live = options.live ?? { l1: { content: { name: 'Lobby', kind: 'room' }, version: 3 } };
  let draft = options.draft;
  const routes: Record<string, Handler> = {
    'POST /api/v1/auth/sign-in': () => ({
      ...tokens(),
      user: { ...tokens().user, timeZone: options.timeZone ?? 'UTC', administrator: options.administrator ?? true },
    }),
    'GET /api/v1/me/permissions': () => ({ permissions: options.permissions ?? editPermissions }),
    'GET /api/v1/locations': () => ({ items: [], nextCursor: null }),
    'GET /api/v1/servers': () => ({ items: [], nextCursor: null }),
    'GET /api/v1/locations/{id}': ({ params }) => live[params['id'] ?? ''] ?? { content: {}, version: 1 },
    'GET /api/v1/drafts': () => ({ items: draft === undefined ? [] : [summaryOf(draft)] }),
    'GET /api/v1/drafts/{id}': () => draft ?? {},
    'GET /api/v1/drafts/{id}/objects/{type}/{objectId}': ({ params }) => {
      const document = live[params['objectId'] ?? ''];
      return document === undefined
        ? { source: 'missing', document: null, liveVersion: null }
        : {
            source: 'live',
            document: { ref: { type: params['type'], id: params['objectId'] }, ...document },
            liveVersion: document.version,
          };
    },
    'GET /api/v1/drafts/{id}/diff': () => ({ items: [] }),
    'GET /api/v1/config/settings': () => ({ publishCommentRequired: false, approvalRequiredFor: [] }),
    // Also matches `POST /config/locks/{lockId}/renew`: same answer, a later expiry.
    'POST /api/v1/config/locks/{type}/{objectId}': ({ params }) => ({
      id: 'lock-1',
      ref: { type: params['type'], id: params['objectId'] },
      user: 'user-1',
      acquiredAt: '2026-12-17T10:00:00Z',
      expiresAt: params['objectId'] === 'renew' ? '2026-12-17T10:31:00Z' : '2026-12-17T10:30:00Z',
    }),
    'DELETE /api/v1/config/locks/{lockId}': () => new Response(null, { status: 204 }),
    ...options.routes,
  };
  return renderOperation({
    signedIn: true,
    ...options,
    storage: { ...(draft === undefined ? {} : { 'config.activeDraft.user-1': draft.id }), ...options.storage },
    extensions: [options.registry === true ? configurationExtension : testExtension, ...(options.extensions ?? [])],
    routes,
  }).then((harness) =>
    Object.assign(harness, {
      setDraft: (next: Draft | undefined) => {
        draft = next;
      },
    }),
  );
}
