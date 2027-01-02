import { useQueries, useQuery } from '@tanstack/react-query';
import { useT } from '@watchpoint/i18n';
import { TabLink, useOperation, useTabs } from '@watchpoint/operation';
import { Button, Table } from '@watchpoint/ui';
import { Plus, TriangleAlert } from 'lucide-react';
import { useDrafts } from '../drafts/DraftProvider.tsx';
import { ConfigPage, PageError } from '../shared/ConfigPage.tsx';
import { valueAt } from '../shared/problems.ts';
import { configPermissions } from '../shared/routes.ts';
import { usePermission } from '../shared/usePermission.ts';
import { defaultQuota, notificationsRoot, quotaFields, useChannels, type ChannelRecord } from './channels.ts';
import { contactsPath, listContacts } from './contacts.ts';
import { MobilePush } from './MobilePush.tsx';
import { People } from './RosterPlan.tsx';
import { rostersApi, rostersPath, type OnDuty } from './rosters.ts';

/** The limits of a channel in words, its own or those of its kind. */
function Quota(props: { channel: ChannelRecord }) {
  const t = useT('app');
  const { document } = props.channel;
  const parts = quotaFields.flatMap((field) => {
    const own = valueAt(document, `/quota/${field}`);
    const count = typeof own === 'number' ? own : defaultQuota[document.kind][field];
    return count === undefined ? [] : [t(`config.notifications.quotaParts.${field}`, { count })];
  });
  return <>{parts.length === 0 ? t('config.notifications.unlimited') : parts.join(' · ')}</>;
}

function Channels(props: { channels: readonly ChannelRecord[] }) {
  const t = useT('app');
  if (props.channels.length === 0) {
    return <p className="text-sm text-wp-text-muted">{t('config.notifications.noChannels')}</p>;
  }
  return (
    <Table data-testid="channels">
      <thead>
        <tr>
          {(['name', 'kind', 'quota', 'state'] as const).map((column) => (
            <th key={column} scope="col">
              {t(`config.notifications.columns.${column}`)}
            </th>
          ))}
        </tr>
      </thead>
      <tbody>
        {[...props.channels]
          .sort((a, b) => a.document.instanceId.localeCompare(b.document.instanceId))
          .map((channel) => {
            const { document } = channel;
            const provider = valueAt(document, '/sms/provider');
            return (
              <tr key={channel.id} data-testid={`channel-${channel.id}`}>
                <td>
                  <TabLink
                    to={`${notificationsRoot}/channels/${channel.id}`}
                    className="inline-flex min-h-8 items-center underline"
                  >
                    <bdi>{document.instanceId}</bdi>
                  </TabLink>
                </td>
                <td>
                  {t(`config.notifications.kinds.${document.kind}`)}
                  {typeof provider === 'string' ? ` (${t(`config.notifications.smsProviders.${provider}`)})` : null}
                </td>
                <td>
                  <Quota channel={channel} />
                </td>
                <td>
                  {t(`config.notifications.states.${document['enabled'] === false ? 'off' : 'on'}`)}
                  {document['isDefault'] === true ? ` · ${t('config.notifications.states.default')}` : null}
                </td>
              </tr>
            );
          })}
      </tbody>
    </Table>
  );
}

/** Who is on duty now; the fallback when nobody else can be reached. */
function Now(props: { duty: OnDuty | undefined }) {
  const t = useT('app');
  const { duty } = props;
  if (duty === undefined) {
    return null;
  }
  return (
    <>
      <People people={duty.onDuty} />
      {duty.usesFallback ? (
        <span className="flex items-center gap-1.5 font-semibold">
          <TriangleAlert className="size-4 shrink-0" aria-hidden="true" />
          <span>
            {t('config.notifications.rosters.onlyFallback')}: <People people={duty.fallback} />
          </span>
        </span>
      ) : null}
    </>
  );
}

function Rosters(props: { canEdit: boolean }) {
  const t = useT('app');
  const { api } = useOperation();
  const { navigate } = useTabs();
  const { draft } = useDrafts();
  const rosters = useQuery({
    queryKey: ['notifications', 'rosters', 'all'],
    queryFn: () => rostersApi(api).list(),
    refetchOnMount: 'always',
  });
  const duties = useQueries({
    queries: (rosters.data ?? []).map((roster) => ({
      queryKey: ['notifications', 'rosters', roster.id, 'now'],
      queryFn: () => rostersApi(api).onDuty(roster.id),
      refetchInterval: 60_000,
      refetchOnMount: 'always' as const,
    })),
  });
  return (
    <section aria-label={t('config.notifications.rosters.title')} className="flex flex-col gap-2">
      <header className="flex items-center gap-2">
        <h2 className="flex-1 text-base font-semibold">{t('config.notifications.rosters.title')}</h2>
        {props.canEdit ? (
          <Button
            size="sm"
            icon={<Plus aria-hidden="true" />}
            disabled={draft === undefined}
            onClick={() => {
              navigate(`${rostersPath}/${crypto.randomUUID()}?new=1`);
            }}
          >
            {t('config.notifications.rosters.new')}
          </Button>
        ) : null}
      </header>
      {props.canEdit && draft === undefined ? (
        <p className="text-sm text-wp-text-muted">{t('config.notifications.newInDraft')}</p>
      ) : null}
      {rosters.error === null ? null : <PageError error={rosters.error} />}
      {rosters.data === undefined ? null : rosters.data.length === 0 ? (
        <p className="text-sm text-wp-text-muted">{t('config.notifications.rosters.none')}</p>
      ) : (
        <Table data-testid="rosters">
          <thead>
            <tr>
              <th scope="col">{t('config.notifications.columns.name')}</th>
              <th scope="col">{t('config.notifications.rosters.now')}</th>
              <td />
            </tr>
          </thead>
          <tbody>
            {rosters.data.map((roster, index) => (
              <tr key={roster.id} data-testid={`roster-${roster.id}`} className="align-top">
                <td>
                  <TabLink to={`${rostersPath}/${roster.id}`} className="inline-flex min-h-8 items-center underline">
                    <bdi>{roster.name}</bdi>
                  </TabLink>
                </td>
                <td>
                  <Now duty={duties[index]?.data} />
                </td>
                <td className="text-end">
                  <TabLink
                    to={`${rostersPath}/${roster.id}/plan`}
                    className="inline-flex min-h-8 items-center underline"
                    aria-label={t('config.notifications.rosters.planOf', { name: roster.name })}
                  >
                    {t('config.notifications.rosters.plan')}
                  </TabLink>
                </td>
              </tr>
            ))}
          </tbody>
        </Table>
      )}
    </section>
  );
}

/** People outside the users who get messages: a roster or an alarm rule can name them. */
function Contacts(props: { canEdit: boolean }) {
  const t = useT('app');
  const { api } = useOperation();
  const { navigate } = useTabs();
  const { draft } = useDrafts();
  const contacts = useQuery({
    queryKey: ['notifications', 'contacts', 'all'],
    queryFn: () => listContacts(api),
    refetchOnMount: 'always',
  });
  return (
    <section aria-label={t('config.notifications.contacts.title')} className="flex flex-col gap-2">
      <header className="flex items-center gap-2">
        <h2 className="flex-1 text-base font-semibold">{t('config.notifications.contacts.title')}</h2>
        {props.canEdit ? (
          <Button
            size="sm"
            icon={<Plus aria-hidden="true" />}
            disabled={draft === undefined}
            onClick={() => {
              navigate(`${contactsPath}/${crypto.randomUUID()}?new=1`);
            }}
          >
            {t('config.notifications.contacts.new')}
          </Button>
        ) : null}
      </header>
      {contacts.error === null ? null : <PageError error={contacts.error} />}
      {contacts.data === undefined ? null : contacts.data.length === 0 ? (
        <p className="text-sm text-wp-text-muted">{t('config.notifications.contacts.none')}</p>
      ) : (
        <Table data-testid="contacts">
          <thead>
            <tr>
              {(['name', 'email', 'phone'] as const).map((column) => (
                <th key={column} scope="col">
                  {t(`config.notifications.contacts.${column}`)}
                </th>
              ))}
            </tr>
          </thead>
          <tbody>
            {contacts.data.map((contact) => (
              <tr key={contact.id} data-testid={`contact-${contact.id}`}>
                <td>
                  <TabLink to={`${contactsPath}/${contact.id}`} className="inline-flex min-h-8 items-center underline">
                    <bdi>{contact.name}</bdi>
                  </TabLink>
                </td>
                <td>
                  <bdi dir="ltr">{contact.email}</bdi>
                </td>
                <td>
                  <bdi dir="ltr">{contact.phone}</bdi>
                </td>
              </tr>
            ))}
          </tbody>
        </Table>
      )}
    </section>
  );
}

/** `/config/notifications` (UIF §9.1): the channels messages leave by, who is on duty, and the people outside the users. */
export function NotificationsPage() {
  const t = useT('app');
  const { api } = useOperation();
  const { navigate } = useTabs();
  const view = usePermission(configPermissions.notificationsView).allowed;
  const canEdit = usePermission(configPermissions.notificationsEdit).allowed;
  const channels = useChannels(api, view);
  return (
    <ConfigPage path={notificationsRoot} title={t('config.sections.notifications')} error={channels.error ?? undefined}>
      <section aria-label={t('config.notifications.channels')} className="flex flex-col gap-2">
        <header className="flex items-center gap-2">
          <h2 className="flex-1 text-base font-semibold">{t('config.notifications.channels')}</h2>
          {canEdit ? (
            <Button
              size="sm"
              icon={<Plus aria-hidden="true" />}
              onClick={() => {
                navigate(`${notificationsRoot}/channels/new`);
              }}
            >
              {t('config.notifications.newChannel')}
            </Button>
          ) : null}
        </header>
        {channels.data === undefined ? null : <Channels channels={channels.data} />}
      </section>
      {view ? <MobilePush canEdit={canEdit} /> : null}
      {view ? <Rosters canEdit={canEdit} /> : null}
      {view ? <Contacts canEdit={canEdit} /> : null}
    </ConfigPage>
  );
}
