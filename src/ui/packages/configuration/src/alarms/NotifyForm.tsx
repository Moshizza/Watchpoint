import { useQueries, useQuery } from '@tanstack/react-query';
import { useT } from '@watchpoint/i18n';
import { PickMany, useOperation } from '@watchpoint/operation';
import { useId, useState } from 'react';
import { fieldClass } from '../registry/fields.tsx';
import { useUsersApi } from '../users/usersApi.ts';
import type { UserGroupRecord } from './alarmApi.ts';

/** Who a message about an alarm goes to, as the API reads it (NOT §4); exactly one member. */
type Recipient =
  | { user: string }
  | { group: string }
  | { contact: string }
  | { roster: string }
  | { address: { channel: string; value: string } };

const channels = ['email', 'sms', 'webhook'] as const;
const email = /^[^\s@]+@[^\s@]+\.[^\s@]+$/;

/** The kind and id of a recipient; one that cannot be read keeps its place, so that it can be taken away. */
function partsOf(recipient: unknown): { kind: string; id: string } {
  if (typeof recipient === 'object' && recipient !== null) {
    const [entry] = Object.entries(recipient as Record<string, unknown>);
    if (entry !== undefined && typeof entry[1] === 'string') {
      return { kind: entry[0], id: entry[1] };
    }
    const address = (recipient as { address?: { value?: unknown } }).address;
    if (typeof address?.value === 'string') {
      return { kind: 'address', id: address.value };
    }
  }
  return { kind: 'invalid', id: typeof recipient === 'string' ? recipient : JSON.stringify(recipient) };
}

const keyOf = (recipient: unknown) => {
  const { kind, id } = partsOf(recipient);
  return `${kind}:${id}`;
};

function recipientOf(key: string): Recipient {
  const at = key.indexOf(':');
  const [kind, id] = [key.slice(0, at), key.slice(at + 1)];
  return kind === 'address' ? { address: { channel: 'email', value: id } } : ({ [kind]: id } as Recipient);
}

/** Contacts or on-call rosters. What the caller may not read is not offered. */
function useNamed(what: 'notification-contacts' | 'rosters'): { id: string; name: string }[] {
  const { api } = useOperation();
  return (
    useQuery({
      queryKey: ['notifications', what],
      queryFn: async () => {
        try {
          return (await api.send<{ items: { id: string; name: string }[] }>('GET', `/api/v1/${what}`)).body.items;
        } catch {
          return [];
        }
      },
    }).data ?? []
  );
}

function useUserNames(text: string, chosen: readonly string[]) {
  const users = useUsersApi();
  const found = useQuery({
    queryKey: ['alarms', 'recipients', text],
    queryFn: async () => {
      try {
        return (await users.users(text, { limit: 20 })).items;
      } catch {
        return [];
      }
    },
  }).data;
  const names = useQueries({
    queries: chosen.map((id) => ({
      queryKey: ['alarms', 'recipientName', id],
      queryFn: async () => {
        try {
          return (await users.user(id)).displayName;
        } catch {
          return null;
        }
      },
      staleTime: 60_000,
    })),
  });
  return {
    found: found ?? [],
    nameOf: (id: string) => found?.find((u) => u.id === id)?.displayName ?? names[chosen.indexOf(id)]?.data,
  };
}

/** The parameters of a `notify` action: the channels, the recipients by name and the template (ALM §14). */
export function NotifyForm(props: {
  parameters: Record<string, unknown>;
  groups: readonly UserGroupRecord[];
  onChange(parameters: Record<string, unknown>): void;
}) {
  const t = useT('app');
  const templateId = useId();
  const [text, setText] = useState('');
  const { parameters } = props;
  const ticked = Array.isArray(parameters['channels']) ? (parameters['channels'] as string[]) : [];
  const recipients: unknown[] = Array.isArray(parameters['recipients']) ? (parameters['recipients'] as unknown[]) : [];
  const parts = recipients.map(partsOf);
  const wanted = text.trim();
  const contacts = useNamed('notification-contacts');
  const rosters = useNamed('rosters');
  const users = useUserNames(
    wanted,
    parts.filter((p) => p.kind === 'user').map((p) => p.id),
  );
  const note = (kind: string) => t(`config.alarms.actions.recipientKinds.${kind}`);
  const nameOf = ({ kind, id }: { kind: string; id: string }) => {
    const known: Record<string, string | null | undefined> = {
      user: users.nameOf(id),
      group: props.groups.find((g) => g.id === id)?.name,
      contact: contacts.find((c) => c.id === id)?.name,
      roster: rosters.find((r) => r.id === id)?.name,
    };
    return kind in known ? (known[kind] ?? t('reportPages.unknown')) : id;
  };
  const matches = (name: string) => name.toLowerCase().includes(wanted.toLowerCase());
  const found = [
    ...props.groups.filter((g) => matches(g.name)).map((g) => ({ kind: 'group', id: g.id, name: g.name })),
    ...users.found.map((u) => ({ kind: 'user', id: u.id, name: u.displayName })),
    ...contacts.filter((c) => matches(c.name)).map((c) => ({ kind: 'contact', id: c.id, name: c.name })),
    ...rosters.filter((r) => matches(r.name)).map((r) => ({ kind: 'roster', id: r.id, name: r.name })),
    ...(email.test(wanted) ? [{ kind: 'address', id: wanted, name: wanted }] : []),
  ];
  // What is empty is left out: then the recipients' own channels and the usual text count.
  const set = (key: string, value: unknown) => {
    const rest = Object.fromEntries(Object.entries(parameters).filter(([name]) => name !== key));
    const empty = value === '' || (Array.isArray(value) && value.length === 0);
    props.onChange(empty ? rest : { ...rest, [key]: value });
  };
  return (
    <div className="flex flex-col gap-3">
      <fieldset className="flex flex-wrap gap-3 text-sm">
        <legend>{t('config.alarms.actions.fields.channels')}</legend>
        {channels.map((channel) => (
          <label key={channel} className="flex items-center gap-1">
            <input
              type="checkbox"
              checked={ticked.includes(channel)}
              onChange={(event) => {
                set('channels', event.target.checked ? [...ticked, channel] : ticked.filter((c) => c !== channel));
              }}
            />
            {t(`config.alarms.actions.channelNames.${channel}`)}
          </label>
        ))}
        {ticked.length === 0 ? (
          <span className="text-wp-text-muted">{t('config.alarms.actions.ownChannels')}</span>
        ) : null}
      </fieldset>
      <PickMany
        label={t('config.alarms.actions.fields.recipients')}
        testId="notify-recipients"
        chosen={parts.map((p) => ({ id: `${p.kind}:${p.id}`, name: nameOf(p), note: note(p.kind) }))}
        found={found.map((f) => ({ id: `${f.kind}:${f.id}`, name: f.name, note: note(f.kind) }))}
        text={text}
        onText={setText}
        onAdd={(key) => {
          set('recipients', [...recipients, recipientOf(key)]);
          setText('');
        }}
        onRemove={(key) => {
          set(
            'recipients',
            recipients.filter((r) => keyOf(r) !== key),
          );
        }}
        none={t('config.alarms.actions.noRecipients')}
        max={100}
      />
      <div className="flex max-w-xs flex-col gap-1 text-sm">
        <label htmlFor={templateId}>{t('config.alarms.actions.fields.template')}</label>
        <input
          id={templateId}
          className={fieldClass}
          value={typeof parameters['template'] === 'string' ? parameters['template'] : ''}
          onChange={(event) => {
            set('template', event.target.value);
          }}
        />
      </div>
    </div>
  );
}
