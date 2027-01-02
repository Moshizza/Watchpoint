import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { formatDateTime, useCulture, useT } from '@watchpoint/i18n';
import { TabLink } from '@watchpoint/operation';
import { Button, Card, Checkbox, Field, Table, TextInput } from '@watchpoint/ui';
import { useState, type ReactNode } from 'react';
import { useUserTimeZone } from '../../drafts/PublishDialog.tsx';
import { notificationsRoot } from '../../notifications/channels.ts';
import { RecipientsField } from '../../notifications/recipients.tsx';
import { PageError } from '../../shared/ConfigPage.tsx';
import { configPermissions } from '../../shared/routes.ts';
import { usePermission } from '../../shared/usePermission.ts';
import {
  useLicenceApi,
  type WarningReach,
  type Warnings as Loaded,
  type WarningSettings,
  type WarningState,
} from './licenceApi.ts';
import { deliveryErrorOf } from './deliveryError.ts';

const warningsKey = ['system', 'licence', 'warnings'] as const;
const maxDays = 90;
const maxSteps = 10;

/** `30, 14, 7`: whole days with anything between them; undefined when it is not that. */
export function daysOf(text: string): number[] | undefined {
  const parts = text.split(/[\s,;،؛]+/).filter((part) => part !== '');
  const days = parts.map(Number);
  return days.length > 0 && days.length <= maxSteps && days.every((d) => Number.isInteger(d) && d >= 1 && d <= maxDays)
    ? [...new Set(days)].sort((a, b) => b - a)
    : undefined;
}

const kinds = ['user', 'group', 'contact'] as const;
const subjects = ['term', 'checkIn', 'grace', 'restriction'] as const;

/** Who is warned about the licence besides those who manage it (LIC §10): people, channels, days, a test, and what became of each message. */
export function Warnings() {
  const t = useT('app');
  const api = useLicenceApi();
  const queryClient = useQueryClient();
  const channelsPage = usePermission(configPermissions.notificationsView).allowed;
  // What is being changed, and the version it was made from: an answer that arrives meanwhile does not take it away.
  const [edit, setEdit] = useState<{ settings: WarningSettings; days: string; etag: string | null } | undefined>();
  const loaded = useQuery({
    queryKey: warningsKey,
    queryFn: () => api.warnings(),
    refetchInterval: (query) =>
      query.state.data?.people.some((p) => p.channels.some((c) => c.test?.status === 'waiting')) === true
        ? 3_000
        : 30_000,
  });
  const store = (answer: Loaded) => {
    queryClient.setQueryData(warningsKey, answer);
    setEdit(undefined);
  };
  const save = useMutation({
    mutationFn: (change: { settings: WarningSettings; etag: string | null }) =>
      api.saveWarnings(change.settings, change.etag),
    onSuccess: store,
  });
  const test = useMutation({
    mutationFn: () => api.testWarnings(),
    onSettled: () => void queryClient.invalidateQueries({ queryKey: warningsKey }),
  });
  const data = loaded.data;
  if (data === undefined) {
    return loaded.error === null ? null : <PageError error={loaded.error} />;
  }
  const settings = edit?.settings ?? data.settings;
  const daysText = edit?.days ?? data.settings.daysBefore.join(', ');
  const days = daysOf(daysText);
  const change = (part: Partial<WarningSettings>, text = daysText) => {
    save.reset();
    setEdit({ settings: { ...settings, ...part }, days: text, etag: edit === undefined ? data.etag : edit.etag });
  };
  const stateOf = (kind: string, instance?: string) => {
    const channel = data.channels.find((c) => c.kind === kind && (instance === undefined || c.instance === instance));
    return t(`config.licence.warnings.${channel === undefined ? 'notReady' : channel.room ? 'ready' : 'noRoom'}`);
  };
  const webhooks = [
    ...new Set([...data.channels.filter((c) => c.kind === 'webhook').map((c) => c.instance), ...settings.webhooks]),
  ];
  const nobody = data.settings.recipients.length + data.settings.webhooks.length === 0;
  const failure = save.error ?? test.error ?? loaded.error;

  return (
    <div data-testid="licence-warnings">
      <Card title={t('config.licence.warnings.title')} className="text-sm">
        <p className="text-wp-text-muted">{t('config.licence.warnings.hint')}</p>
        <form
          className="flex flex-col gap-4"
          onSubmit={(event) => {
            event.preventDefault();
            if (edit !== undefined && days !== undefined) {
              save.mutate({ settings: { ...settings, daysBefore: days }, etag: edit.etag });
            }
          }}
        >
          <RecipientsField
            label={t('config.licence.warnings.who')}
            testId="warning-recipients"
            recipients={settings.recipients.map((r) => ({ [r.kind]: r.id }))}
            names={Object.fromEntries(
              data.settings.recipients.map((r, index) => [`${r.kind}:${r.id}`, data.names[index] ?? '']),
            )}
            kinds={kinds}
            none={t('config.licence.warnings.nobody')}
            max={50}
            onChange={(next) => {
              change({
                recipients: next.flatMap((r) =>
                  kinds.flatMap((kind) => {
                    const id = (r as Record<string, unknown>)[kind];
                    return typeof id === 'string' ? [{ kind, id }] : [];
                  }),
                ),
              });
            }}
          />
          <Group label={t('config.licence.warnings.how')}>
            {(['email', 'sms'] as const).map((kind) => (
              <Checkbox
                key={kind}
                checked={settings[kind]}
                hint={stateOf(kind)}
                onChange={(event) => {
                  change({ [kind]: event.target.checked });
                }}
              >
                {t(`config.licence.warnings.channels.${kind}`)}
              </Checkbox>
            ))}
            {webhooks.map((instance) => (
              <Checkbox
                key={instance}
                checked={settings.webhooks.includes(instance)}
                hint={stateOf('webhook', instance)}
                onChange={(event) => {
                  change({
                    webhooks: event.target.checked
                      ? [...settings.webhooks, instance]
                      : settings.webhooks.filter((w) => w !== instance),
                  });
                }}
              >
                {t('config.licence.warnings.webhook', { name: instance })}
              </Checkbox>
            ))}
            {channelsPage ? (
              <TabLink to={notificationsRoot} className="self-start underline">
                {t('config.licence.warnings.channelsPage')}
              </TabLink>
            ) : (
              <p className="text-wp-text-muted">{t('config.licence.warnings.channelsElsewhere')}</p>
            )}
          </Group>
          <Group label={t('config.licence.warnings.when')}>
            <Field
              label={t('config.licence.warnings.days')}
              hint={t('config.licence.warnings.daysHint', { max: maxDays })}
              error={days === undefined ? t('config.licence.warnings.daysWrong', { max: maxDays }) : undefined}
              className="max-w-sm"
            >
              <TextInput
                size="sm"
                dir="ltr"
                value={daysText}
                onChange={(event) => {
                  change({}, event.target.value);
                }}
              />
            </Field>
            <Checkbox
              checked={settings.dailyInGrace}
              hint={t('config.licence.warnings.dailyHint')}
              onChange={(event) => {
                change({ dailyInGrace: event.target.checked });
              }}
            >
              {t('config.licence.warnings.daily')}
            </Checkbox>
          </Group>
          <Group label={t('config.licence.warnings.what')}>
            {subjects.map((subject) => (
              <Checkbox
                key={subject}
                checked={settings.tell[subject]}
                onChange={(event) => {
                  change({ tell: { ...settings.tell, [subject]: event.target.checked } });
                }}
              >
                {t(`config.licence.warnings.subjects.${subject}`)}
              </Checkbox>
            ))}
          </Group>
          {failure === null ? null : <PageError error={failure} />}
          <div className="flex flex-wrap gap-2">
            <Button
              type="submit"
              variant="primary"
              disabled={edit === undefined || days === undefined || save.isPending}
            >
              {t('config.licence.warnings.save')}
            </Button>
            <Button
              disabled={edit === undefined || save.isPending}
              onClick={() => {
                save.reset();
                setEdit(undefined);
                void loaded.refetch();
              }}
            >
              {t('config.licence.warnings.discard')}
            </Button>
            <Button
              disabled={edit !== undefined || nobody || test.isPending}
              onClick={() => {
                test.mutate();
              }}
            >
              {t('config.licence.warnings.test')}
            </Button>
          </div>
        </form>
        {data.people.length === 0 ? null : <People people={data.people} />}
      </Card>
    </div>
  );
}

function Group({ label, children }: { label: string; children: ReactNode }) {
  return (
    <fieldset className="flex flex-col gap-2">
      <legend className="mb-1 font-semibold">{label}</legend>
      {children}
    </fieldset>
  );
}

function People({ people }: { people: Loaded['people'] }) {
  const t = useT('app');
  const none: WarningReach = { channel: 'email', problem: null, warning: null, test: null };
  return (
    <Table className="[&_td]:align-top" data-testid="warned-people">
      <thead>
        <tr>
          {['name', 'channel', 'lastWarning', 'lastTest'].map((column) => (
            <th key={column} scope="col">
              {t(`config.licence.warnings.${column}`)}
            </th>
          ))}
        </tr>
      </thead>
      <tbody>
        {people.flatMap((person) => {
          const name = person.name === '' ? t('reportPages.unknown') : person.name;
          // Somebody without any channel has a line, too.
          return (person.channels.length === 0 ? [none] : person.channels).map((reach, index) => {
            const problem =
              person.problem ?? (person.channels.length === 0 ? 'noChannelChosen' : (reach.problem ?? undefined));
            return (
              <tr key={`${person.recipient?.id ?? person.name}-${reach.channel}`}>
                <td>{index === 0 ? <bdi>{name}</bdi> : <span className="sr-only">{name}</span>}</td>
                <td>
                  {person.channels.length === 0 ? null : (
                    <p>{t(`config.licence.warnings.channels.${reach.channel}`)}</p>
                  )}
                  {problem === undefined ? null : (
                    <p className="text-wp-state-fault-fg">{t(`config.licence.warnings.problems.${problem}`)}</p>
                  )}
                </td>
                <td>
                  <State state={reach.warning} channel={reach.channel} />
                </td>
                <td>
                  <State state={reach.test} channel={reach.channel} />
                </td>
              </tr>
            );
          });
        })}
      </tbody>
    </Table>
  );
}

const waits = ['licence_room', 'quota', 'quiet_hours'];

/** Where a message is, since when, and why it waits or did not go out. */
function State({ state, channel }: { state: WarningState | null; channel: string }) {
  const t = useT('app');
  const errorText = useT('errors');
  const { culture } = useCulture();
  const timeZone = useUserTimeZone();
  if (state === null) {
    return <span className="text-wp-text-muted">{t('config.licence.warnings.never')}</span>;
  }
  const at = (time: string) => formatDateTime(time, { culture, timeZone, style: 'short' });
  const error = state.status === 'sent' ? null : state.error;
  const ours = error !== null && error !== 'notifications.channel.invalid' && /^notifications(\.[a-z_]+)+$/.test(error);
  const waiting = error !== null && waits.includes(error);
  const reason =
    error === null
      ? undefined
      : waiting
        ? t(`config.licence.warnings.waits.${error}`)
        : ours
          ? errorText(error, { reason: '', instance: t(`config.licence.warnings.channels.${channel}`) })
          : t(`config.licence.warnings.errors.${deliveryErrorOf(error)}`);
  return (
    <>
      <p>
        {t(`config.licence.warnings.statuses.${state.status}`)} · {at(state.at)}
      </p>
      {reason === undefined ? null : <p className="break-words text-wp-text-muted">{reason}</p>}
      {error === null || waiting || ours ? null : (
        // For the technician, as the channel gave it.
        <p className="text-xs break-words text-wp-text-muted">
          <bdi dir="ltr">{error}</bdi>
        </p>
      )}
      {state.nextAttemptAt === null ? null : (
        <p className="text-wp-text-muted">{t('config.licence.warnings.next', { time: at(state.nextAttemptAt) })}</p>
      )}
    </>
  );
}
