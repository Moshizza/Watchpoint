import { problem, type Handler } from '@watchpoint/operation/testing';
import type { Draft } from '../shared/configApi.ts';
import { planType } from '../synoptics/planStore.ts';
import { draftOf, renderConfig, type ConfigOptions } from './fixtures.tsx';

export const planPermissions = ['config.synoptics.view', 'config.synoptics.edit', 'operate.devices.view'];

export const planContent = (id: string, elements: object[], name = 'Ground floor') => ({
  schemaVersion: 1,
  id,
  kind: 'plan',
  name: { en: name },
  canvas: { width: 1000, height: 800 },
  layers: [{ id: 'l', name: { en: 'Plan' } }],
  elements: elements.map((e, i) => ({ id: `e${String(i)}`, layer: 'l', ...e })),
});

/** A draft as the server keeps it: every change needs the version it is based on and makes a new one. */
export function planServer(published: Record<string, object>, draft: Draft = draftOf()) {
  const contents = new Map<string, unknown>();
  const server = {
    draft,
    contents,
    /** The next writes answer this. */
    refuse: undefined as Response | (() => Response) | undefined,
    addresses: { items: [], links: [] } as object | Response,
    /** The symbols there are (`GET /synoptics/symbols`). */
    library: { types: [], site: [], smart: [], changesSmart: true } as object | Response,
    /** The published smart symbols (`GET /synoptics/symbols/{id}`). */
    symbols: {} as Record<string, object>,
    writes: [] as { id: string; operation: string; content: unknown }[],
    /** Somebody changes the draft: another object, or a plan in it. */
    change(id: string, content: unknown, operation: 'create' | 'update' | 'delete' = 'update', type = planType) {
      const entry = {
        entryId: `e-${id}`,
        ref: { type, id },
        operation,
        baseVersion: operation === 'create' ? null : 3,
        updatedAt: new Date(1_800_000_000_000 + server.draft.version).toISOString(),
      };
      contents.set(id, content);
      server.draft = {
        ...server.draft,
        version: server.draft.version + 1,
        entries: [...server.draft.entries.filter((e) => e.ref.id !== id), entry],
      };
      return entry;
    },
  };
  const routes: Record<string, Handler> = {
    'GET /api/v1/drafts/{id}': () => server.draft,
    'GET /api/v1/synoptics': () => ({
      items: Object.entries(published).map(([id, content]) => ({
        id,
        kind: 'plan',
        name: (content as { name: object }).name,
      })),
      nextCursor: null,
    }),
    // Before the plan of any id: the first route that fits answers.
    'GET /api/v1/synoptics/web-addresses': () => server.addresses,
    'GET /api/v1/synoptics/symbols': () => server.library,
    'GET /api/v1/synoptics/symbols/{id}': ({ params }) => {
      const document = server.symbols[params['id'] ?? ''];
      return document === undefined ? problem(404, 'synoptics.symbol.not_found') : { version: 3, document };
    },
    'GET /api/v1/synoptics/{id}': ({ params }) => {
      const document = published[params['id'] ?? ''];
      return document === undefined ? problem(404, 'synoptics.document.not_found') : { version: 3, document };
    },
    'GET /api/v1/drafts/{id}/entries/{entryId}': ({ params }) => {
      const entry = server.draft.entries.find((e) => e.entryId === params['entryId']);
      return { ...entry, content: contents.get(entry?.ref.id ?? '') };
    },
    'GET /api/v1/drafts/{id}/objects/{type}/{objectId}': ({ params }) => {
      const id = params['objectId'] ?? '';
      const drafted = contents.get(id);
      const content = drafted ?? published[id];
      return content === undefined
        ? { source: 'missing', document: null, liveVersion: null }
        : {
            source: drafted === undefined ? 'live' : 'draft',
            document: { ref: { type: planType, id }, version: 3, content },
            liveVersion: published[id] === undefined ? null : 3,
          };
    },
    'PUT /api/v1/drafts/{id}/entries': async ({ request }) => {
      if (server.refuse !== undefined) {
        const answer = typeof server.refuse === 'function' ? server.refuse() : server.refuse.clone();
        return answer;
      }
      if (request.headers.get('If-Match') !== `"${String(server.draft.version)}"`) {
        return problem(412, 'common.version.conflict');
      }
      const body = (await request.json()) as {
        ref: { id: string; type: string };
        operation: 'create' | 'update' | 'delete';
        content: unknown;
      };
      server.writes.push({ id: body.ref.id, operation: body.operation, content: body.content });
      const entry = server.change(body.ref.id, body.content, body.operation, body.ref.type);
      return { draft: server.draft, entry, problems: [] };
    },
  };
  return Object.assign(server, { routes });
}

export const renderPlans = (
  server: ReturnType<typeof planServer>,
  path: string,
  options: ConfigOptions & { noDraft?: boolean } = {},
) =>
  renderConfig({
    registry: true,
    permissions: planPermissions,
    initialEntries: [path],
    ...(options.noDraft === true ? {} : { draft: server.draft }),
    ...options,
    routes: { ...server.routes, ...options.routes },
  });
