import { useT } from '@watchpoint/i18n';
import { TabLink, useOperation, useTabs } from '@watchpoint/operation';
import { ConfigPage } from '../shared/ConfigPage.tsx';
import { buttonClass } from '../shared/Dialog.tsx';
import { valueAt } from '../shared/problems.ts';
import { configPermissions } from '../shared/routes.ts';
import { usePermission } from '../shared/usePermission.ts';
import { defaultQuota, notificationsRoot, quotaFields, useChannels, type ChannelRecord } from './channels.ts';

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
    <table className="w-full text-sm" data-testid="channels">
      <thead>
        <tr>
          {(['name', 'kind', 'quota', 'state'] as const).map((column) => (
            <th key={column} scope="col" className="text-start">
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
                  <TabLink to={`${notificationsRoot}/channels/${channel.id}`} className="underline">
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
    </table>
  );
}

/** `/config/notifications` (UIF §9.1): the channels messages leave by. */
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
          <h2 className="flex-1 font-medium">{t('config.notifications.channels')}</h2>
          {canEdit ? (
            <button
              type="button"
              className={buttonClass}
              onClick={() => {
                navigate(`${notificationsRoot}/channels/new`);
              }}
            >
              {t('config.notifications.newChannel')}
            </button>
          ) : null}
        </header>
        {channels.data === undefined ? null : <Channels channels={channels.data} />}
      </section>
    </ConfigPage>
  );
}
