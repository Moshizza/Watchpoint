import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { useT } from '@watchpoint/i18n';
import { TabLink, useOperation, useTabs } from '@watchpoint/operation';
import { useState } from 'react';
import { useParams } from 'react-router';
import { ConfigPage, PageError } from '../shared/ConfigPage.tsx';
import { buttonClass, primaryButtonClass } from '../shared/Dialog.tsx';
import { configPermissions } from '../shared/routes.ts';
import { usePermission } from '../shared/usePermission.ts';
import { useAllUsers, useGroupRecords, useUserNames, usersKeys } from './queries.ts';
import { useUsersApi, type GroupRecord } from './usersApi.ts';

const fieldClass = 'rounded border border-wp-border bg-wp-surface px-2 py-1 text-sm';
export const usersEdit = 'config.users.edit';

type GroupFields = Omit<GroupRecord, 'id' | 'version'>;

/** `/config/groups`: user groups with their member and manager counts (RGT §8). */
export function GroupsPage() {
  const t = useT('app');
  const groups = useGroupRecords();
  const edit = usePermission(usersEdit).allowed;
  return (
    <ConfigPage
      path="/config/groups"
      title={t('config.sections.groups')}
      error={groups.error ?? undefined}
      toolbar={
        edit ? (
          <TabLink to="/config/groups/new" className={primaryButtonClass}>
            {t('config.users.groups.new')}
          </TabLink>
        ) : null
      }
    >
      {groups.data !== undefined && groups.data.length === 0 ? (
        <p className="text-wp-text-muted">{t('config.users.groups.none')}</p>
      ) : (
        <table className="w-full text-sm" data-testid="groups">
          <thead>
            <tr>
              <th scope="col">{t('config.users.groups.name')}</th>
              <th scope="col">{t('config.users.groups.description')}</th>
              <th scope="col">{t('config.users.groups.members')}</th>
              <th scope="col">{t('config.users.groups.managers')}</th>
            </tr>
          </thead>
          <tbody>
            {(groups.data ?? []).map((group) => (
              <tr key={group.id}>
                <td>
                  <TabLink to={`/config/groups/${group.id}`}>
                    <bdi>{group.name}</bdi>
                  </TabLink>
                </td>
                <td>
                  <bdi>{group.description ?? ''}</bdi>
                </td>
                <td>{t('config.users.groups.memberCount', { count: group.members.length })}</td>
                <td>{group.managers.length}</td>
              </tr>
            ))}
          </tbody>
        </table>
      )}
    </ConfigPage>
  );
}

/** A list of users with a picker to add one and a button to remove each. */
function UserList(props: {
  label: string;
  testId: string;
  value: string[];
  readOnly: boolean;
  onChange(value: string[]): void;
}) {
  const t = useT('app');
  const users = useAllUsers().data ?? [];
  const name = useUserNames();
  const [pick, setPick] = useState('');
  const candidates = users.filter((user) => !props.value.includes(user.id));
  return (
    <fieldset className="flex flex-col gap-2" data-testid={props.testId}>
      <legend className="text-sm font-medium">{props.label}</legend>
      <ul className="flex flex-col gap-1 text-sm">
        {props.value.map((id) => (
          <li key={id} className="flex items-center gap-2">
            <bdi>{name(id)}</bdi>
            {props.readOnly ? null : (
              <button
                type="button"
                className={buttonClass}
                aria-label={t('config.users.groups.removeNamed', { name: name(id) })}
                onClick={() => {
                  props.onChange(props.value.filter((other) => other !== id));
                }}
              >
                {t('config.users.groups.remove')}
              </button>
            )}
          </li>
        ))}
      </ul>
      {props.readOnly ? null : (
        <div className="flex gap-2">
          <select
            className={fieldClass}
            aria-label={t('config.users.groups.pick', { list: props.label })}
            value={pick}
            onChange={(event) => {
              setPick(event.target.value);
            }}
          >
            <option value="">{t('config.users.groups.pickUser')}</option>
            {candidates.map((user) => (
              <option key={user.id} value={user.id}>
                {user.displayName}
              </option>
            ))}
          </select>
          <button
            type="button"
            className={buttonClass}
            disabled={pick === ''}
            onClick={() => {
              props.onChange([...props.value, pick]);
              setPick('');
            }}
          >
            {t('config.users.groups.add')}
          </button>
        </div>
      )}
    </fieldset>
  );
}

/**
 * `/config/groups/:id` (`new` creates): name, description, members and managers (UIF §10). Editable with
 * `config.users.edit` or by a manager of the group; the server stays the authority.
 */
export function GroupEditor() {
  const t = useT('app');
  const params = useParams();
  const id = params['id'] ?? '';
  const creating = id === 'new';
  const api = useUsersApi();
  const queryClient = useQueryClient();
  const { auth } = useOperation();
  const { navigate } = useTabs();
  const me = auth.session?.user?.['id'];
  const canEdit = usePermission(usersEdit).allowed;
  const view = usePermission(configPermissions.usersView).allowed;
  const group = useQuery({
    queryKey: usersKeys.group(id),
    queryFn: () => api.group(id),
    enabled: !creating && view,
  });
  // The form shows the stored group with the caller's edits on top; a save drops the edits.
  const [edits, setDraft] = useState<GroupFields | undefined>(undefined);
  const draft: GroupFields = edits ?? {
    name: group.data?.name ?? '',
    description: group.data?.description ?? null,
    members: group.data?.members ?? [],
    managers: group.data?.managers ?? [],
  };
  const manager = typeof me === 'string' && (group.data?.managers.includes(me) ?? false);
  const editable = canEdit || (!creating && manager);
  const body = {
    name: draft.name.trim(),
    ...(draft.description === null ? {} : { description: draft.description }),
    members: draft.members,
    managers: draft.managers,
  };
  const save = useMutation({
    mutationFn: async () => (creating ? api.createGroup(body) : api.updateGroup(id, body, group.data?.version ?? 0)),
    onSuccess: async (saved) => {
      await queryClient.invalidateQueries({ queryKey: usersKeys.groups });
      queryClient.setQueryData(usersKeys.group(saved.id), saved);
      setDraft(undefined);
      if (creating) {
        navigate(`/config/groups/${saved.id}`, { replace: true });
      }
    },
  });
  const remove = useMutation({
    mutationFn: () => api.deleteGroup(id),
    onSuccess: async () => {
      await queryClient.invalidateQueries({ queryKey: usersKeys.groups });
      navigate('/config/groups');
    },
  });
  return (
    <ConfigPage
      path="/config/groups"
      title={creating ? t('config.users.groups.new') : (group.data?.name ?? t('config.sections.groups'))}
      error={group.error ?? undefined}
      toolbar={
        editable ? (
          <>
            {creating || !canEdit ? null : (
              <button type="button" className={buttonClass} onClick={() => remove.mutate()}>
                {t('config.users.groups.delete')}
              </button>
            )}
            <button
              type="button"
              className={primaryButtonClass}
              disabled={draft.name.trim() === '' || save.isPending}
              onClick={() => {
                save.mutate();
              }}
            >
              {t('config.users.groups.save')}
            </button>
          </>
        ) : null
      }
    >
      <div className="flex max-w-2xl flex-col gap-3" data-testid="group-editor">
        {save.error === null ? null : <PageError error={save.error} />}
        {remove.error === null ? null : <PageError error={remove.error} />}
        {save.isSuccess ? (
          <p role="status" className="text-sm">
            {t('config.users.groups.saved')}
          </p>
        ) : null}
        <label className="flex flex-col gap-1 text-sm">
          {t('config.users.groups.name')}
          <input
            className={fieldClass}
            value={draft.name}
            readOnly={!editable}
            onChange={(event) => {
              setDraft({ ...draft, name: event.target.value });
            }}
          />
        </label>
        <label className="flex flex-col gap-1 text-sm">
          {t('config.users.groups.description')}
          <textarea
            className={fieldClass}
            value={draft.description ?? ''}
            readOnly={!editable}
            onChange={(event) => {
              setDraft({ ...draft, description: event.target.value });
            }}
          />
        </label>
        <UserList
          label={t('config.users.groups.members')}
          testId="group-members"
          value={draft.members}
          readOnly={!editable}
          onChange={(members) => {
            setDraft({ ...draft, members });
          }}
        />
        <UserList
          label={t('config.users.groups.managers')}
          testId="group-managers"
          value={draft.managers}
          readOnly={!canEdit}
          onChange={(managers) => {
            setDraft({ ...draft, managers });
          }}
        />
      </div>
    </ConfigPage>
  );
}
