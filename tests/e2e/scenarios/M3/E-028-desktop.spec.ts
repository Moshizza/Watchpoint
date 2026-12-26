/**
 * E-028 — The configuration is changed from the desktop only (Architecture/tests/e2e-scenarios.md §4).
 * The rights of `config1` do not help on another client, and a desktop does not help `op4`, who has none. The web app
 * itself (step 1) comes with T6.08.
 */
import { expect, test } from '@playwright/test';
import {
  adminLogin,
  adminPassword,
  ApiDriver,
  m3Password,
  prepareM3,
  startNode,
  type RunningNode,
} from '../../harness/index.ts';

let node: RunningNode;

test.beforeEach(async () => {
  node = await startNode({ seed: 'm3-site.json' });
});

test.afterEach(async () => {
  const errors = (await node?.unexpectedErrors()) ?? [];
  await node?.dispose();
  expect(errors, 'node logged unexpected errors').toEqual([]);
});

interface AuditEntry {
  action: string;
  outcome: string;
  actor: { displayName: string; client: string };
  details: { method: string; route: string };
}

test('E-028 configuration endpoints refuse non-desktop clients', async () => {
  const admin = await ApiDriver.signIn(adminLogin, adminPassword);
  await prepareM3(admin);
  const config1 = await ApiDriver.signIn('config1', m3Password);
  const draft: { id: string } = await config1.post('/api/v1/drafts', { name: 'From the desktop' });
  const changes = [
    { method: 'PUT', path: `/api/v1/drafts/${draft.id}/entries`, route: '/api/v1/drafts/{id}/entries' },
    { method: 'POST', path: '/api/v1/rights-copy/apply', route: '/api/v1/rights-copy/apply' },
    { method: 'POST', path: '/api/v1/maintenance', route: '/api/v1/maintenance' },
  ];

  // Steps 2 and 3: the same person, the same rights, another client. Each attempt is in the audit.
  for (const kind of ['web', 'mobile'] as const) {
    const elsewhere = await ApiDriver.signIn('config1', m3Password, node.url, kind);
    for (const { method, path } of changes) {
      await expect(
        elsewhere.api.request(method, path, { body: {} }),
        `${kind}: ${method} ${path}`,
      ).rejects.toMatchObject({
        status: 403,
        code: 'api.client_kind.not_allowed',
      });
    }
    await expect
      .poll(async () => {
        const items = await admin.audit<AuditEntry>('config.changeRefused');
        return items
          .filter((entry) => entry.actor.client.toLowerCase() === kind)
          .map(({ outcome, details }) => `${outcome.toLowerCase()} ${details.method} ${normal(details.route)}`)
          .sort();
      })
      .toEqual(changes.map(({ method, route }) => `denied ${method} ${route}`).sort());
  }

  // Step 4: at a desktop the rights decide.
  const op4 = await ApiDriver.signIn('op4', m3Password);
  const hq = await admin.locationNamed('HQ');
  const own = await op4.raw('POST', '/api/v1/drafts', { body: { name: 'Not allowed' } });
  await expect(
    op4.raw('PUT', `/api/v1/drafts/${((await own.json()) as { id: string }).id}/entries`, {
      body: { ref: { type: 'registry.location', id: hq.id }, operation: 'delete' },
      headers: { 'if-match': own.headers.get('etag') ?? '' },
    }),
  ).rejects.toThrow(/: 403 .*common\.forbidden/);
  for (const { method, path } of changes.slice(1)) {
    await expect(op4.api.request(method, path, { body: {} }), `op4: ${method} ${path}`).rejects.toMatchObject({
      status: 403,
      code: 'common.forbidden',
    });
  }
});

/** A route as the document of the API writes it. */
const normal = (route: string) => `/${route.replace(/^\//, '').replace(/:guid\}/g, '}')}`;
