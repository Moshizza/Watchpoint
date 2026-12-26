import type { ApiClient } from '@watchpoint/api-client';
import { ifMatch } from '../shared/configApi.ts';
import type { ConfigObjectType } from '../shared/objectTypes.ts';
import { notificationsRoot } from './channels.ts';

/** Somebody outside the users who gets messages (NOT §5). */
export interface ContactRecord {
  id: string;
  version: number;
  name: string;
  email?: string | null;
  phone?: string | null;
  language?: string | null;
  timeZone?: string | null;
  preferredChannels?: string[] | null;
  notes?: string | null;
}

const root = '/api/v1/notification-contacts';
export const contactsPath = `${notificationsRoot}/contacts`;

export const listContacts = async (api: ApiClient) =>
  (await api.send<{ items: ContactRecord[] }>('GET', root)).body.items;

const text = { type: 'string', 'x-wp-ui': { custom: true } } as const;

export const contactObjectType: ConfigObjectType = {
  type: 'notifications.contact',
  labelKey: 'config.notifications.contact',
  route: (id) => `${contactsPath}/${id}`,
  read: async (api, id) => {
    const { version, ...contact } = (await api.send<ContactRecord>('GET', `${root}/${id}`)).body;
    const content = Object.entries(contact).filter(([key, value]) => key !== 'id' && value !== null);
    return { content: Object.fromEntries(content), version };
  },
  quickEdit: (api, id, content, version) =>
    api.send('PUT', `${root}/${id}`, { body: content, headers: ifMatch(version) }),
  schema: {
    type: 'object',
    required: ['name'],
    properties: {
      name: { ...text, minLength: 1, maxLength: 200 },
      email: text,
      phone: text,
      language: text,
      timeZone: text,
      preferredChannels: { type: 'array', 'x-wp-ui': { custom: true } },
      notes: text,
    },
  },
  label: (content) => (typeof content?.['name'] === 'string' ? content['name'] : undefined),
};
