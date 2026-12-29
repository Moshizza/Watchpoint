import type { ApiClient } from '@watchpoint/api-client';
import { describe, expect, it } from 'vitest';
import { alarmApi } from './alarms/alarmApi.ts';
import { integrationsApi } from './integrations/integrationsApi.ts';
import { registryApi } from './registry/registryApi.ts';
import { systemApi } from './system/systemApi.ts';
import { usersApi } from './users/usersApi.ts';

/** A server with 2,500 of everything, which gives 100 at once when nobody says how many, and never more than 1,000. */
const all = Array.from({ length: 2500 }, (_, index) => ({ id: String(index) }));
const asked: URL[] = [];
const request = (_: string, path: string) => {
  const url = new URL(path, 'http://server');
  asked.push(url);
  const from = Number(url.searchParams.get('cursor') ?? 0);
  const to = from + Math.min(Number(url.searchParams.get('limit') ?? 100), 1000);
  return Promise.resolve({ items: all.slice(from, to), nextCursor: to < all.length ? String(to) : null });
};
const api = {
  request,
  send: async (method: string, path: string) => ({ status: 200, body: await request(method, path) }),
} as unknown as ApiClient;
const registry = registryApi(api);
const users = usersApi(api);
const integrations = integrationsApi(api);

describe('lists of the configuration that are needed as a whole', () => {
  it.each<[string, () => Promise<readonly unknown[]>, string]>([
    ['places', registry.locations, '/api/v1/locations?view=configuration'],
    ['tags', registry.tags, '/api/v1/tags?view=configuration'],
    ['tag families', registry.tagFamilies, '/api/v1/tag-families?view=configuration'],
    ['custom fields', registry.customFields, '/api/v1/custom-fields?view=configuration'],
    ['servers', registry.servers, '/api/v1/servers?view=configuration'],
    ['devices with a tag', () => registry.allDevices({ tag: 't' }), '/api/v1/devices?tag=t'],
    ['devices under a device', () => registry.children('d'), '/api/v1/devices/d/children?'],
    ['links of a device', () => registry.links('d'), '/api/v1/devices/d/links?view=configuration'],
    ['device types', () => alarmApi(api).types(), '/api/v1/types?role=device'],
    ['groups for alarms', () => alarmApi(api).userGroups(), '/api/v1/user-groups?'],
    ['users', users.allUsers, '/api/v1/users?'],
    ['groups', users.groups, '/api/v1/user-groups?'],
    ['sessions of a user', () => users.sessions('u'), '/api/v1/sessions?user=u'],
    ['sessions', users.allSessions, '/api/v1/sessions?all=true'],
    ['packages', integrations.packages, '/api/v1/packages?'],
    ['connections', integrations.connections, '/api/v1/connections?'],
    ['upgrades', integrations.batches, '/api/v1/connections/upgrades?'],
    ['found devices', () => integrations.discovered('c'), '/api/v1/connections/c/discovered?'],
    ['servers of a connection', () => integrations.servers('c'), '/api/v1/servers?connection=c&view=configuration'],
    ['proofs of the audit log', () => systemApi(api).verification(), '/api/v1/audit/verification?'],
  ])('UIF-U-220 all %s are read, however many pages they have', async (_, read, path) => {
    asked.length = 0;
    expect(await read()).toEqual(all);
    expect(asked).toHaveLength(3);
    for (const url of asked) {
      url.searchParams.delete('limit');
      url.searchParams.delete('cursor');
      expect(`${url.pathname}?${url.searchParams.toString()}`).toBe(path);
    }
  });
});
