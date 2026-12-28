import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { formatDateTime, useCulture, useT } from '@watchpoint/i18n';
import { TabLink } from '@watchpoint/operation';
import { DateTimeInput } from '@watchpoint/ui';
import { useId, useMemo, useState } from 'react';
import { useUserTimeZone } from '../drafts/PublishDialog.tsx';
import { ConfigPage, PageError } from '../shared/ConfigPage.tsx';
import { buttonClass, Dialog, primaryButtonClass } from '../shared/Dialog.tsx';
import { configPermissions } from '../shared/routes.ts';
import { usePermission } from '../shared/usePermission.ts';
import { BeyondGiverSection } from './BeyondGiver.tsx';
import { NewScriptUser } from './NewScriptUser.tsx';
import { useAllUsers, useGroupRecords, usersKeys } from './queries.ts';
import {
  isProtectedAccount,
  useIsAdministrator,
  useUsersApi,
  validityState,
  type DriftRecord,
  type GroupBulkAction,
  type UserRecord,
  type UsersApi,
} from './usersApi.ts';

import { usersEdit } from './GroupsEditor.tsx';
const fieldClass = 'rounded border border-wp-border bg-wp-surface px-2 py-1 text-sm';

/** Drift statuses (RGT §9 `DriftStatus`), in the filter's order. */
export const driftStatuses = [
  'NotFromTemplate',
  'InSync',
  'TemplateChanged',
  'ModifiedManually',
  'TemplateChangedAndModified',
] as const;

/** Bulk actions on a selection (the IDN user endpoints) and on a group (`POST /user-groups/{id}/bulk`, RGT §8). */
export const selectionActions = ['disable', 'extendValidity', 'signOut', 'resetMfa'] as const;
export const groupActions: readonly GroupBulkAction[] = [
  'disable',
  'extendValidity',
  'signOut',
  'forcePasswordChange',
  'resetMfa',
];

/** The drift state of a user's rights with its template (RGT §9), with a tooltip and the re-apply action. */
export function DriftBadge(props: { drift: DriftRecord | undefined; templateName?: string; canReapply: boolean }) {
  const t = useT('app');
  const { drift } = props;
  if (drift === undefined || drift.status === 'NotFromTemplate') {
    return null;
  }
  const inSync = drift.status === 'InSync';
  const tooltip = t('config.users.drift.tooltip', {
    template: props.templateName ?? drift.template ?? '',
    added: drift.manualAdditions,
    missing: drift.missingFromTemplate,
    changed: drift.changedFromTemplate,
  });
  return (
    <span className="flex items-center gap-1" data-testid={`drift-${drift.user}`} data-status={drift.status}>
      <span
        title={tooltip}
        className={`rounded px-1.5 py-0.5 text-xs ${
          inSync ? 'text-wp-text-muted' : 'bg-wp-state-warning-bg text-wp-state-warning-fg'
        }`}
      >
        {t(`config.users.drift.status.${drift.status}`)}
      </span>
      <span className="sr-only">{tooltip}</span>
      {!inSync && props.canReapply && drift.lastOperation !== null ? (
        <TabLink to={`/config/rights-copy?reapply=${encodeURIComponent(drift.lastOperation)}`}>
          {t('config.users.drift.reapply')}
        </TabLink>
      ) : null}
    </span>
  );
}

/** Runs a selection bulk action user by user (IDN §7.2); answers the users that failed. */
export async function runSelectionAction(
  api: UsersApi,
  users: readonly UserRecord[],
  action: (typeof selectionActions)[number],
  validUntil: string | undefined,
): Promise<string[]> {
  const failed: string[] = [];
  for (const user of users) {
    try {
      switch (action) {
        case 'disable':
          await api.updateUser(user, { enabled: false });
          break;
        case 'extendValidity':
          await api.updateUser(user, { validUntil: validUntil ?? null });
          break;
        case 'signOut':
          for (const session of await api.sessions(user.id)) {
            await api.revokeSession(session.id);
          }
          break;
        case 'resetMfa':
          await api.resetMfa(user.id);
          break;
      }
    } catch {
      failed.push(user.id);
    }
  }
  return failed;
}

/** Confirmation of a bulk action, on the selected users or on a group's members. */
function BulkDialog(props: { selection: readonly UserRecord[]; onClose(done: boolean): void }) {
  const t = useT('app');
  const api = useUsersApi();
  const queryClient = useQueryClient();
  const timeZone = useUserTimeZone();
  const groups = useGroupRecords().data ?? [];
  const allUsers = useAllUsers().data;
  const names = useMemo(() => new Map((allUsers ?? []).map((u) => [u.id, u.displayName])), [allUsers]);
  const administrator = useIsAdministrator();
  const bySelection = props.selection.length > 0;
  // U8 (IDN §3): a non-administrator leaves administrators and break-glass out; MFA reset needs an administrator.
  const selection = administrator ? props.selection : props.selection.filter((user) => !isProtectedAccount(user));
  const skipped = props.selection.length - selection.length;
  const [group, setGroup] = useState('');
  const [action, setAction] = useState<GroupBulkAction>('disable');
  const [validUntil, setValidUntil] = useState(() => new Date(Date.now() + 30 * 24 * 3_600_000));
  const ids = { group: useId(), action: useId() };
  const actions = (bySelection ? selectionActions : groupActions).filter(
    (name: GroupBulkAction) => administrator || name !== 'resetMfa',
  );
  const run = useMutation({
    mutationFn: async (): Promise<string[]> => {
      const until = action === 'extendValidity' ? validUntil.toISOString() : undefined;
      if (bySelection) {
        return runSelectionAction(api, selection, action as (typeof selectionActions)[number], until);
      }
      return (await api.groupBulk(group, action, until)).failed;
    },
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: usersKeys.users });
    },
  });
  const target = bySelection ? selection.length : (groups.find((g) => g.id === group)?.members.length ?? 0);
  const failed = run.data;
  return (
    <Dialog
      title={t('config.users.bulk.title')}
      onClose={() => {
        props.onClose(failed !== undefined);
      }}
      testId="bulk-dialog"
      footer={
        failed === undefined ? (
          <>
            <button
              type="button"
              className={buttonClass}
              onClick={() => {
                props.onClose(false);
              }}
            >
              {t('dialog.cancel')}
            </button>
            <button
              type="button"
              className={primaryButtonClass}
              disabled={run.isPending || (bySelection ? selection.length === 0 : group === '')}
              onClick={() => {
                run.mutate();
              }}
            >
              {t('config.users.bulk.confirm')}
            </button>
          </>
        ) : (
          <button
            type="button"
            className={primaryButtonClass}
            onClick={() => {
              props.onClose(true);
            }}
          >
            {t('dialog.close')}
          </button>
        )
      }
    >
      {failed === undefined ? (
        <div className="flex flex-col gap-2 text-sm">
          {bySelection ? null : (
            <div className="flex flex-col gap-1">
              <label htmlFor={ids.group}>{t('config.users.bulk.group')}</label>
              <select
                id={ids.group}
                className={fieldClass}
                value={group}
                onChange={(event) => {
                  setGroup(event.target.value);
                }}
              >
                <option value="">{t('config.users.bulk.pickGroup')}</option>
                {groups.map((g) => (
                  <option key={g.id} value={g.id}>
                    {g.name}
                  </option>
                ))}
              </select>
            </div>
          )}
          <div className="flex flex-col gap-1">
            <label htmlFor={ids.action}>{t('config.users.bulk.action')}</label>
            <select
              id={ids.action}
              className={fieldClass}
              value={action}
              onChange={(event) => {
                setAction(event.target.value as GroupBulkAction);
              }}
            >
              {actions.map((name) => (
                <option key={name} value={name}>
                  {t(`config.users.bulk.actions.${name}`)}
                </option>
              ))}
            </select>
          </div>
          {action === 'extendValidity' ? (
            <fieldset className="flex flex-col gap-1">
              <legend>{t('config.users.bulk.validUntil')}</legend>
              <DateTimeInput value={validUntil} timeZone={timeZone} onChange={setValidUntil} />
            </fieldset>
          ) : null}
          {skipped > 0 ? (
            <p role="note" data-testid="bulk-skipped">
              {t('config.users.bulk.skippedProtected', { count: skipped })}
            </p>
          ) : null}
          <p role="alert" data-testid="bulk-summary">
            {t(`config.users.bulk.summary.${action}`, { count: target })}
          </p>
          {run.error === null ? null : <PageError error={run.error} />}
        </div>
      ) : (
        <p data-testid="bulk-result" role="status">
          {failed.length === 0
            ? t('config.users.bulk.done')
            : t('config.users.bulk.failed', {
                count: failed.length,
                users: failed.map((id) => names.get(id) ?? id).join(', '),
              })}
        </p>
      )}
    </Dialog>
  );
}

/**
 * `/config/users` (UIF §10): name, login, kind, groups, enabled, validity, last sign-in, MFA and the drift badge;
 * filters by text, group, kind and drift status; bulk actions on the selection or on a group, with confirmation; the
 * grants beyond what their giver has now, on demand.
 */
export function UsersPage() {
  const t = useT('app');
  const api = useUsersApi();
  const { culture } = useCulture();
  const timeZone = useUserTimeZone();
  const view = usePermission(configPermissions.usersView).allowed;
  const edit = usePermission(usersEdit).allowed;
  const editRights = usePermission('config.rights.edit').allowed;
  const rights = usePermission(configPermissions.rightsView).allowed;
  const users = useAllUsers();
  const groups = useGroupRecords().data ?? [];
  const all = useMemo(() => users.data ?? [], [users.data]);
  const ids = useMemo(() => all.map((user) => user.id), [all]);
  const drift = useQuery({
    queryKey: [...usersKeys.users, 'drift', ids],
    queryFn: () => api.drift(ids),
    enabled: view && ids.length > 0,
  });
  const driftOf = useMemo(() => new Map((drift.data ?? []).map((item) => [item.user, item])), [drift.data]);
  const names = useMemo(() => new Map(all.map((user) => [user.id, user.displayName])), [all]);
  const [text, setText] = useState('');
  const [group, setGroup] = useState('');
  const [kind, setKind] = useState('');
  const [driftStatus, setDriftStatus] = useState('');
  const [selected, setSelected] = useState<ReadonlySet<string>>(new Set());
  const [bulk, setBulk] = useState<'selection' | 'group' | undefined>(undefined);
  const [creating, setCreating] = useState(false);
  const filterIds = { text: useId(), group: useId(), kind: useId(), drift: useId() };
  const [now] = useState(() => new Date());
  const shown = all.filter((user) => {
    const needle = text.trim().toLowerCase();
    if (
      needle !== '' &&
      !user.displayName.toLowerCase().includes(needle) &&
      !user.login.toLowerCase().includes(needle)
    ) {
      return false;
    }
    if (group !== '' && !(groups.find((g) => g.id === group)?.members.includes(user.id) ?? false)) {
      return false;
    }
    if (kind !== '' && user.kind !== kind) {
      return false;
    }
    return driftStatus === '' || (driftOf.get(user.id)?.status ?? 'NotFromTemplate') === driftStatus;
  });
  const selection = all.filter((user) => selected.has(user.id));
  const toggle = (id: string, on: boolean) => {
    setSelected((current) => {
      const next = new Set(current);
      if (on) {
        next.add(id);
      } else {
        next.delete(id);
      }
      return next;
    });
  };
  const when = (value: string | null | undefined) =>
    value === null || value === undefined ? '' : formatDateTime(value, { culture, timeZone, style: 'short' });
  const validityText = (user: UserRecord) => {
    const state = validityState(user, now);
    if (state === 'pending') {
      return t('config.users.validity.from', { at: when(user.validFrom) });
    }
    if (user.validUntil === undefined || user.validUntil === null) {
      return t('config.users.validity.always');
    }
    return t(state === 'expired' ? 'config.users.validity.expired' : 'config.users.validity.until', {
      at: when(user.validUntil),
    });
  };
  const mfaText = (user: UserRecord) =>
    user.mfa === undefined ? '' : t(`config.users.mfa.${user.mfa}`) + (user.mfaEnrolled === true ? ' ✓' : '');
  const allShownSelected = shown.length > 0 && shown.every((user) => selected.has(user.id));
  return (
    <ConfigPage
      path="/config/users"
      title={t('config.sections.users')}
      error={users.error ?? undefined}
      toolbar={
        edit ? (
          <div className="flex items-center gap-2">
            {editRights ? (
              <button
                type="button"
                className={buttonClass}
                onClick={() => {
                  setCreating(true);
                }}
              >
                {t('config.users.script.new')}
              </button>
            ) : null}
            <span className="text-sm" data-testid="users-selection">
              {t('config.users.grid.selected', { count: selection.length })}
            </span>
            <button
              type="button"
              className={buttonClass}
              disabled={selection.length === 0}
              onClick={() => {
                setBulk('selection');
              }}
            >
              {t('config.users.bulk.onSelection')}
            </button>
            <button
              type="button"
              className={buttonClass}
              onClick={() => {
                setBulk('group');
              }}
            >
              {t('config.users.bulk.onGroup')}
            </button>
          </div>
        ) : null
      }
    >
      {creating ? (
        <NewScriptUser
          onClose={() => {
            setCreating(false);
          }}
        />
      ) : null}
      <div className="flex flex-wrap items-end gap-3 text-sm" data-testid="users-filters">
        <div className="flex flex-col gap-1">
          <label htmlFor={filterIds.text}>{t('config.users.grid.search')}</label>
          <input
            id={filterIds.text}
            type="search"
            className={fieldClass}
            value={text}
            onChange={(event) => {
              setText(event.target.value);
            }}
          />
        </div>
        <div className="flex flex-col gap-1">
          <label htmlFor={filterIds.group}>{t('config.users.grid.group')}</label>
          <select
            id={filterIds.group}
            className={fieldClass}
            value={group}
            onChange={(event) => {
              setGroup(event.target.value);
            }}
          >
            <option value="">{t('config.users.grid.any')}</option>
            {groups.map((g) => (
              <option key={g.id} value={g.id}>
                {g.name}
              </option>
            ))}
          </select>
        </div>
        <div className="flex flex-col gap-1">
          <label htmlFor={filterIds.kind}>{t('config.users.grid.kind')}</label>
          <select
            id={filterIds.kind}
            className={fieldClass}
            value={kind}
            onChange={(event) => {
              setKind(event.target.value);
            }}
          >
            <option value="">{t('config.users.grid.any')}</option>
            <option value="person">{t('config.users.kind.person')}</option>
            <option value="template">{t('config.users.kind.template')}</option>
            <option value="script">{t('config.users.kind.script')}</option>
          </select>
        </div>
        <div className="flex flex-col gap-1">
          <label htmlFor={filterIds.drift}>{t('config.users.grid.drift')}</label>
          <select
            id={filterIds.drift}
            className={fieldClass}
            value={driftStatus}
            onChange={(event) => {
              setDriftStatus(event.target.value);
            }}
          >
            <option value="">{t('config.users.grid.any')}</option>
            {driftStatuses.map((status) => (
              <option key={status} value={status}>
                {t(`config.users.drift.status.${status}`)}
              </option>
            ))}
          </select>
        </div>
      </div>
      {rights ? <BeyondGiverSection /> : null}
      <table className="w-full text-sm" data-testid="users-grid">
        <thead>
          <tr className="text-start">
            {edit ? (
              <th scope="col">
                <input
                  type="checkbox"
                  aria-label={t('config.users.grid.selectAll')}
                  checked={allShownSelected}
                  onChange={(event) => {
                    const on = event.target.checked;
                    for (const user of shown) {
                      toggle(user.id, on);
                    }
                  }}
                />
              </th>
            ) : null}
            {['name', 'login', 'kind', 'groups', 'enabled', 'validity', 'lastSignIn', 'mfa', 'drift'].map((column) => (
              <th key={column} scope="col" className="text-start">
                {t(`config.users.grid.columns.${column}`)}
              </th>
            ))}
          </tr>
        </thead>
        <tbody>
          {shown.map((user) => {
            const userDrift = driftOf.get(user.id);
            return (
              <tr key={user.id} data-testid={`user-${user.id}`}>
                {edit ? (
                  <td>
                    <input
                      type="checkbox"
                      aria-label={t('config.users.grid.select', { name: user.displayName })}
                      checked={selected.has(user.id)}
                      onChange={(event) => {
                        toggle(user.id, event.target.checked);
                      }}
                    />
                  </td>
                ) : null}
                <td>
                  <TabLink to={`/config/users/${encodeURIComponent(user.id)}`}>{user.displayName}</TabLink>
                </td>
                <td>
                  <bdi>{user.login}</bdi>
                </td>
                <td>{t(`config.users.kind.${user.kind}`)}</td>
                <td>
                  {groups
                    .filter((g) => g.members.includes(user.id))
                    .map((g) => g.name)
                    .join(', ')}
                </td>
                <td>{t(user.enabled ? 'config.users.grid.yes' : 'config.users.grid.no')}</td>
                <td data-testid={`validity-${user.id}`}>{validityText(user)}</td>
                <td>{user.lastSignInAt === null ? t('config.users.grid.never') : when(user.lastSignInAt)}</td>
                <td>{mfaText(user)}</td>
                <td>
                  <DriftBadge
                    drift={userDrift}
                    canReapply={editRights}
                    {...(userDrift?.template === null || userDrift === undefined
                      ? {}
                      : { templateName: names.get(userDrift.template) ?? userDrift.template })}
                  />
                </td>
              </tr>
            );
          })}
        </tbody>
      </table>
      {users.data !== undefined && shown.length === 0 ? (
        <p className="text-wp-text-muted">{t('config.users.grid.none')}</p>
      ) : null}
      {bulk === undefined ? null : (
        <BulkDialog
          selection={bulk === 'selection' ? selection : []}
          onClose={(done) => {
            setBulk(undefined);
            if (done) {
              setSelected(new Set());
            }
          }}
        />
      )}
    </ConfigPage>
  );
}
