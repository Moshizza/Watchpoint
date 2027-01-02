import { useQuery } from '@tanstack/react-query';
import type { ApiClient } from '@watchpoint/api-client';
import { ifMatch, type DiffChange } from '../shared/configApi.ts';
import type { ConfigObjectType } from '../shared/objectTypes.ts';
import { withValueAt } from '../shared/problems.ts';

export const notificationsRoot = '/config/notifications';
export const channelType = 'notifications.channel';

export const channelKinds = ['email', 'sms', 'webhook', 'push'] as const;
export type ChannelKind = (typeof channelKinds)[number];

/** A channel's document as the API gives it (NOT §7.1): the settings of its kind are read and written by JSON pointer. */
export type ChannelDocument = Record<string, unknown> & { instanceId: string; kind: ChannelKind };

export interface ChannelRecord {
  id: string;
  document: ChannelDocument;
  version: number;
}

/** Limits that count when a channel sets none (NOT §11). */
export const defaultQuota: Record<ChannelKind, { perHour?: number; perDay?: number; perRecipientPerHour?: number }> = {
  sms: { perHour: 100, perDay: 500, perRecipientPerHour: 20 },
  email: { perHour: 2000 },
  webhook: {},
  push: {},
};

export const quotaFields = ['perHour', 'perDay', 'perRecipientPerHour'] as const;

/** The settings of a new SMS channel of a provider, and of a new channel of a kind. */
export const newSms = (provider: string): Record<string, unknown> => ({
  provider,
  ...(provider === 'generic'
    ? { method: 'POST', format: 'json', bodyTemplate: '{"to":"{{to}}","text":"{{text}}"}', authentication: 'none' }
    : provider === 'modem'
      ? { modem: { baud: 115200, parity: 'none', flowControl: 'none' } }
      : {}),
});

export function newChannel(kind: ChannelKind): ChannelDocument {
  const settings = {
    email: { host: '', from: '', port: 587, security: 'startTls', authentication: 'none' },
    sms: newSms('twilio'),
    webhook: { url: '', preset: 'generic' },
    push: { detailed: false },
  };
  return { instanceId: '', kind, enabled: true, isDefault: false, [kind]: settings[kind] };
}

/** The document to send: empty fields are left out, so that the server says what is missing. */
export function withoutEmpty(value: unknown): unknown {
  if (typeof value !== 'object' || value === null || Array.isArray(value)) {
    return value;
  }
  return Object.fromEntries(
    Object.entries(value)
      .filter(([, field]) => field !== undefined && field !== null && field !== '')
      // A header without a value is one, too.
      .map(([key, field]) => [key, key === 'headers' ? field : withoutEmpty(field)]),
  );
}

/** The single values of a document by JSON pointer; a list is one value. */
function leaves(value: unknown, at = ''): Map<string, unknown> {
  if (typeof value !== 'object' || value === null || Array.isArray(value)) {
    return new Map(value === undefined || value === null || value === '' ? [] : [[at, value]]);
  }
  return new Map(Object.entries(value).flatMap(([key, child]) => [...leaves(child, `${at}/${key}`)]));
}

/** The values that differ between two documents. */
export function channelChanges(before: ChannelDocument, after: ChannelDocument): DiffChange[] {
  const [from, to] = [leaves(before), leaves(after)];
  return [...new Set([...from.keys(), ...to.keys()])]
    .filter((path) => JSON.stringify(from.get(path)) !== JSON.stringify(to.get(path)))
    .map((path) => ({ path, before: from.get(path), after: to.get(path) }));
}

/** What somebody else stored, with what was changed here put back on it, value by value. */
export const withMyChanges = (base: ChannelDocument, mine: ChannelDocument, theirs: ChannelDocument): ChannelDocument =>
  channelChanges(base, mine).reduce<unknown>(
    (document, change) => withValueAt(document, change.path, change.after),
    theirs,
  ) as ChannelDocument;

const passwords = /\/(password|secret|clientSecret|refreshToken|signingSecret|pin)$/;

/** Changes to show: of a password only that it changed, not the id under which it is stored. */
export const shownChanges = (changes: readonly DiffChange[]): DiffChange[] =>
  changes.map((change) => {
    const hidden = (value: unknown) => (value === undefined ? undefined : '•••');
    return passwords.test(change.path)
      ? { ...change, before: hidden(change.before), after: hidden(change.after) }
      : change;
  });

const root = '/api/v1/notification-channels';

export function channelsApi(api: ApiClient) {
  return {
    list: async () => (await api.send<{ items: ChannelRecord[] }>('GET', root)).body.items,
    /** New passwords go next to the document, by the path of their field; they never come back. */
    save: async (
      channel: { id: string; version: number } | undefined,
      document: ChannelDocument,
      secrets: Readonly<Record<string, string>>,
    ) => {
      const body = { document: withoutEmpty(document), secrets };
      return channel === undefined
        ? (await api.send<ChannelRecord>('POST', root, { body })).body
        : (await api.send<ChannelRecord>('PUT', `${root}/${channel.id}`, { body, headers: ifMatch(channel.version) }))
            .body;
    },
    remove: async (id: string) => {
      await api.send('DELETE', `${root}/${id}`);
    },
    test: async (channelInstance: string, address: string) =>
      (
        await api.send<{ success: boolean; detail?: string | null }>('POST', '/api/v1/notifications/test', {
          body: { channelInstance, address },
        })
      ).body,
  };
}

export const channelsKey = ['notifications', 'channels'] as const;

export function useChannels(api: ApiClient, enabled = true) {
  return useQuery({ queryKey: channelsKey, queryFn: () => channelsApi(api).list(), enabled });
}

/** Channels in drafts and versions (a rollback, an import): by name, with the way to the page. They are edited there. */
export const channelObjectType: ConfigObjectType = {
  type: channelType,
  labelKey: 'config.notifications.channel',
  route: (id) => `${notificationsRoot}/channels/${id}`,
  read: async (api, id) => {
    const found = (await channelsApi(api).list()).find((channel) => channel.id === id);
    return { content: found?.document ?? {}, version: found?.version ?? 0 };
  },
  label: (content) => (typeof content?.['instanceId'] === 'string' ? content['instanceId'] : undefined),
};
