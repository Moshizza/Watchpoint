import { useQuery } from '@tanstack/react-query';
import { useT } from '@watchpoint/i18n';
import { useOperation, useTabs } from '@watchpoint/operation';
import { Badge, Tab, TabList, TabPanel, Tabs } from '@watchpoint/ui';
import { useParams, useSearchParams } from 'react-router';
import { ConfigPage } from '../shared/ConfigPage.tsx';
import { configPermissions } from '../shared/routes.ts';
import { usePermission } from '../shared/usePermission.ts';
import { useGroupRecords, usersKeys } from './queries.ts';
import { SessionsTable } from '../system/SessionsGrid.tsx';
import { EffectiveRightsInspector, RightsEditor } from './RightsEditor.tsx';
import { AuditTab, IdentityTab, SecurityTab } from './UserTabs.tsx';
import { isScript, isTemplate, useUsersApi, type UserRecord } from './usersApi.ts';

export const rightsEdit = 'config.rights.edit';

/** Tabs of the user editor (UIF §10); templates have no security tab, and who never signs in no sessions either. */
export function userTabs(user: Pick<UserRecord, 'kind'> | undefined): string[] {
  const tabs = ['identity', 'security', 'groups', 'rights', 'sessions', 'audit'];
  if (user !== undefined && isScript(user)) {
    return tabs.filter((tab) => tab !== 'security' && tab !== 'sessions');
  }
  return user !== undefined && isTemplate(user) ? tabs.filter((tab) => tab !== 'security') : tabs;
}

function GroupsTab(props: { userId: string }) {
  const t = useT('app');
  const groups = (useGroupRecords().data ?? []).filter((group) => group.members.includes(props.userId));
  return groups.length === 0 ? (
    <p className="text-sm text-wp-text-muted">{t('config.users.editor.noGroup')}</p>
  ) : (
    <ul className="flex flex-col gap-1 text-sm" data-testid="user-groups">
      {groups.map((group) => (
        <li key={group.id}>
          <bdi>{group.name}</bdi>
        </li>
      ))}
    </ul>
  );
}

/** The rights tab: the grants editor and the effective rights inspector; one's own rights are read-only. */
export function RightsTab(props: { userId: string }) {
  const t = useT('app');
  const { auth } = useOperation();
  const edit = usePermission(rightsEdit).allowed;
  const own = auth.session?.user?.['id'] === props.userId;
  return (
    <div className="flex flex-col gap-4">
      <RightsEditor
        userId={props.userId}
        readOnly={own || !edit}
        {...(own ? { readOnlyReason: t('config.users.rights.ownReadOnly') } : {})}
      />
      <EffectiveRightsInspector userId={props.userId} />
    </div>
  );
}

/** `/config/users/:id`: a user's tabs (UIF §10). */
export function UserEditor() {
  const t = useT('app');
  const params = useParams();
  const id = params['id'] ?? '';
  const [search] = useSearchParams();
  const { navigate } = useTabs();
  const api = useUsersApi();
  const view = usePermission(configPermissions.usersView).allowed;
  const user = useQuery({ queryKey: usersKeys.user(id), queryFn: () => api.user(id), enabled: view && id !== '' });
  const tabs = userTabs(user.data);
  const requested = search.get('tab') ?? 'identity';
  const tab = tabs.includes(requested) ? requested : 'identity';
  return (
    <ConfigPage
      path="/config/users"
      title={user.data?.displayName ?? t('config.sections.users')}
      error={user.error ?? undefined}
      toolbar={
        user.data !== undefined && isTemplate(user.data) ? (
          <span data-testid="template-chip">
            <Badge>{t('config.users.template')}</Badge>
          </span>
        ) : user.data !== undefined && isScript(user.data) ? (
          <span data-testid="script-chip">
            <Badge>{t('config.users.script.chip')}</Badge>
          </span>
        ) : null
      }
    >
      <Tabs
        value={tab}
        onValueChange={(name) => {
          navigate(`/config/users/${encodeURIComponent(id)}?tab=${name}`, { replace: true });
        }}
      >
        <TabList label={t('config.users.editor.tabs')}>
          {tabs.map((name) => (
            <Tab key={name} value={name}>
              {t(`config.users.editor.tab.${name}`)}
            </Tab>
          ))}
        </TabList>
        <TabPanel value={tab} className="flex flex-col gap-3">
          {user.data === undefined ? null : tab === 'identity' ? (
            <IdentityTab key={user.data.version} user={user.data} />
          ) : tab === 'security' ? (
            <SecurityTab key={user.data.version} user={user.data} />
          ) : tab === 'groups' ? (
            <GroupsTab userId={id} />
          ) : tab === 'rights' ? (
            <RightsTab userId={id} />
          ) : tab === 'sessions' ? (
            <SessionsTable user={id} />
          ) : (
            <AuditTab user={user.data} />
          )}
        </TabPanel>
      </Tabs>
    </ConfigPage>
  );
}
