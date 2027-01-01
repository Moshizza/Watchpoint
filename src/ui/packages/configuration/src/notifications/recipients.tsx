import { useQueries, useQuery } from '@tanstack/react-query';
import { useT } from '@watchpoint/i18n';
import { PickMany, useOperation } from '@watchpoint/operation';
import { Field, Select } from '@watchpoint/ui';
import { useState } from 'react';
import { useUserGroups } from '../alarms/queries.ts';
import { useUsersApi } from '../users/usersApi.ts';
import { HeldInput, wholeNumber } from './HeldInput.tsx';

/** Who a message about an alarm goes to, as the API reads it (NOT §4); exactly one member. */
export type Recipient =
  | { user: string }
  | { group: string }
  | { contact: string }
  | { roster: string; step?: string | boolean }
  | { address: { channel: string; value: string } };

const email = /^[^\s@]+@[^\s@]+\.[^\s@]+$/;

/** The kind and id of a recipient; one that cannot be read keeps its place, so that it can be taken away. */
function partsOf(recipient: unknown): { kind: string; id: string } {
  if (typeof recipient === 'object' && recipient !== null) {
    for (const kind of ['user', 'group', 'contact', 'roster']) {
      const id = (recipient as Record<string, unknown>)[kind];
      if (typeof id === 'string') {
        return { kind, id };
      }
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
        return await users.users(text, 20);
      } catch {
        return { items: [], nextCursor: null };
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
    found: found?.items ?? [],
    more: found?.nextCursor != null,
    nameOf: (id: string) => found?.items.find((u) => u.id === id)?.displayName ?? names[chosen.indexOf(id)]?.data,
  };
}

export const recipientKinds = ['group', 'user', 'contact', 'roster', 'address'] as const;
export type RecipientKind = (typeof recipientKinds)[number];

/** The names of recipients, and those that fit a text. */
function useRecipientNames(recipients: readonly unknown[], text: string, sent: Readonly<Record<string, string>> = {}) {
  const t = useT('app');
  const parts = recipients.map(partsOf);
  const contacts = useNamed('notification-contacts');
  const rosters = useNamed('rosters');
  const groups = useUserGroups() ?? [];
  const users = useUserNames(
    text,
    parts.filter((p) => p.kind === 'user').map((p) => p.id),
  );
  const nameOf = ({ kind, id }: { kind: string; id: string }) => {
    const known: Record<string, string | null | undefined> = {
      user: users.nameOf(id),
      group: groups.find((g) => g.id === id)?.name,
      contact: contacts.find((c) => c.id === id)?.name,
      roster: rosters.find((r) => r.id === id)?.name,
    };
    return kind in known ? (known[kind] ?? (sent[`${kind}:${id}`] || t('reportPages.unknown'))) : id;
  };
  const matches = (name: string) => name.toLowerCase().includes(text.toLowerCase());
  const found: { kind: RecipientKind; id: string; name: string }[] = [
    ...groups.filter((g) => matches(g.name)).map((g) => ({ kind: 'group' as const, id: g.id, name: g.name })),
    ...users.found.map((u) => ({ kind: 'user' as const, id: u.id, name: u.displayName })),
    ...contacts.filter((c) => matches(c.name)).map((c) => ({ kind: 'contact' as const, id: c.id, name: c.name })),
    ...rosters.filter((r) => matches(r.name)).map((r) => ({ kind: 'roster' as const, id: r.id, name: r.name })),
    ...(email.test(text) ? [{ kind: 'address' as const, id: text, name: text }] : []),
  ];
  return { parts, nameOf, found, more: users.more };
}

/** Recipients chosen by name, in the order in which they were added (NOT §4). */
export function RecipientsField(props: {
  label: string;
  testId: string;
  recipients: readonly unknown[];
  kinds: readonly RecipientKind[];
  onChange(recipients: unknown[]): void;
  /** Shown when nobody is chosen. */
  none: string;
  max: number;
  /** Names that came with the recipients, by `kind:id`, for a caller who may not read the lists. */
  names?: Readonly<Record<string, string>>;
}) {
  const t = useT('app');
  const [text, setText] = useState('');
  const { parts, nameOf, found, more } = useRecipientNames(props.recipients, text.trim(), props.names);
  const note = (kind: string) => t(`config.alarms.actions.recipientKinds.${kind}`);
  return (
    <PickMany
      label={props.label}
      testId={props.testId}
      chosen={parts.map((p) => ({
        id: `${p.kind}:${p.id}`,
        name: nameOf(p),
        note: note(p.kind),
      }))}
      found={found
        .filter((f) => props.kinds.includes(f.kind))
        .map((f) => ({ id: `${f.kind}:${f.id}`, name: f.name, note: note(f.kind) }))}
      more={more && props.kinds.includes('user')}
      text={text}
      onText={setText}
      onAdd={(key) => {
        props.onChange([...props.recipients, recipientOf(key)]);
        setText('');
      }}
      onRemove={(key) => {
        props.onChange(props.recipients.filter((r) => keyOf(r) !== key));
      }}
      none={props.none}
      max={props.max}
    />
  );
}

/** Minutes between two calls of a roster (`"step": "00:05:00"`, `true` = 5); undefined = everybody at once. */
export function stepMinutes(step: unknown): number | undefined {
  if (step === true) {
    return 5;
  }
  const match = typeof step === 'string' ? /^(\d{1,2}):(\d{2}):\d{2}$/.exec(step) : null;
  return match === null ? undefined : Number(match[1]) * 60 + Number(match[2]);
}

export const stepOf = (minutes: number) =>
  `${String(Math.floor(minutes / 60)).padStart(2, '0')}:${String(minutes % 60).padStart(2, '0')}:00`;

/** For each roster among the recipients: everybody on duty at once, or one after the other (NOT §10). */
export function RosterSteps(props: { recipients: readonly unknown[]; onChange(recipients: unknown[]): void }) {
  const t = useT('app');
  const { parts, nameOf } = useRecipientNames(props.recipients, '');
  const set = (index: number, step: string | undefined) => {
    props.onChange(
      props.recipients.map((r, i) =>
        i === index ? { roster: parts[index]?.id, ...(step === undefined ? {} : { step }) } : r,
      ),
    );
  };
  return (
    <>
      {parts.map((part, index) => {
        if (part.kind !== 'roster') {
          return null;
        }
        const minutes = stepMinutes((props.recipients[index] as { step?: unknown }).step);
        const name = nameOf(part);
        return (
          <div key={part.id} className="flex flex-wrap items-center gap-2 text-sm" data-testid={`step-${part.id}`}>
            <Select
              aria-label={t('config.alarms.actions.rosterCall', { name })}
              size="sm"
              className="w-auto!"
              value={minutes === undefined ? 'all' : 'step'}
              onChange={(event) => {
                set(index, event.target.value === 'all' ? undefined : stepOf(5));
              }}
            >
              <option value="all">{t('config.alarms.actions.rosterAll', { name })}</option>
              <option value="step">{t('config.alarms.actions.rosterStep', { name })}</option>
            </Select>
            {minutes === undefined ? null : (
              <Field label={t('config.alarms.actions.rosterMinutes')} className="max-w-xs">
                <HeldInput
                  type="number"
                  min={1}
                  max={240}
                  step={1}
                  className="w-20!"
                  value={String(minutes)}
                  parse={wholeNumber(1, 240)}
                  onValue={(next) => {
                    set(index, stepOf(next));
                  }}
                />
              </Field>
            )}
          </div>
        );
      })}
    </>
  );
}
