import { useQuery } from '@tanstack/react-query';
import { ApiError } from '@watchpoint/api-client';
import { useT } from '@watchpoint/i18n';
import { MoreFound, TabLink, useErrorText } from '@watchpoint/operation';
import { useMemo, useState } from 'react';
import { useDraftObject, useObjectSave } from '../forms/useDraftObject.ts';
import { useLocationPaths, useNameText, useRegistryApi, useTagRecords } from '../registry/queries.ts';
import { PageError } from '../shared/ConfigPage.tsx';
import { buttonClass, primaryButtonClass } from '../shared/Dialog.tsx';
import { GrantDialog } from './GrantDialog.tsx';
import { usePermissionCatalogue, usePermissionText, useUserNames, usersKeys } from './queries.ts';
import {
  grantSource,
  grantsType,
  useUsersApi,
  type GrantConstraints,
  type GrantRecord,
  type GrantScope,
  type PermissionRecord,
} from './usersApi.ts';

const fieldClass = 'rounded border border-wp-border bg-wp-surface px-2 py-1 text-sm';
const chipClass = 'rounded bg-wp-accent/15 px-1.5 py-0.5 text-xs';

/** Text of a scope: "Everything", or each kind with its references by name. */
export function useScopeText(): (scope: GrantScope) => string {
  const t = useT('app');
  const paths = useLocationPaths();
  const name = useNameText();
  const tags = useTagRecords().data;
  return useMemo(() => {
    const tagNames = new Map((tags ?? []).map((tag) => [tag.id, name(tag.name)]));
    return (scope) => {
      if (scope.everything) {
        return t('config.users.grant.everything');
      }
      const parts: string[] = [];
      for (const field of [
        'locations',
        'sites',
        'servers',
        'devices',
        'categories',
        'types',
        'tagsAny',
        'tagsExclude',
      ] as const) {
        const values = scope[field];
        if (Array.isArray(values) && values.length > 0) {
          const shown = values.map((value) =>
            field === 'locations' || field === 'sites'
              ? (paths.get(value) ?? value)
              : field === 'tagsAny' || field === 'tagsExclude'
                ? (tagNames.get(value) ?? value)
                : value,
          );
          parts.push(`${t(`config.users.grant.scopeKinds.${field}`)}: ${shown.join(', ')}`);
        }
      }
      return parts.join('; ');
    };
  }, [t, paths, name, tags]);
}

/** Chips of a grant's constraints. */
export function ConstraintChips(props: { constraints: GrantConstraints | null }) {
  const t = useT('app');
  const c = props.constraints ?? {};
  const chips: string[] = [];
  if (c.requireReason === true) {
    chips.push(t('config.users.grant.constraints.requireReason'));
  }
  if (c.requireFourEyes === true) {
    chips.push(t('config.users.grant.constraints.requireFourEyes'));
  }
  if (c.requireStepUp === true) {
    chips.push(t('config.users.grant.constraints.requireStepUp'));
  }
  if (typeof c.maxDurationSeconds === 'number') {
    chips.push(t('config.users.grant.chips.maxDuration', { seconds: c.maxDurationSeconds }));
  }
  if (typeof c.priorityMin === 'number' || typeof c.priorityMax === 'number') {
    chips.push(t('config.users.grant.chips.priority', { min: c.priorityMin ?? '', max: c.priorityMax ?? '' }));
  }
  if (Array.isArray(c.clientKinds) && c.clientKinds.length > 0) {
    chips.push(c.clientKinds.map((kind) => t(`config.users.clientKinds.${kind}`)).join(', '));
  }
  if (typeof c.maxLookbackSeconds === 'number') {
    chips.push(t('config.users.grant.chips.maxLookback', { seconds: c.maxLookbackSeconds }));
  }
  if (typeof c.ptzPriority === 'number') {
    chips.push(t('config.users.grant.chips.ptzPriority', { priority: c.ptzPriority }));
  }
  return (
    <span className="flex flex-wrap gap-1" data-testid="constraint-chips">
      {chips.map((chip) => (
        <span key={chip} className={chipClass}>
          {chip}
        </span>
      ))}
    </span>
  );
}

/** Where a grant comes from, with a link to the copy operation (RGT §10). */
function SourceCell(props: { grant: GrantRecord }) {
  const t = useT('app');
  const userName = useUserNames();
  const source = grantSource(props.grant);
  if (source.kind === 'copiedFrom') {
    return (
      <TabLink to={`/config/rights-copy?tab=history&operation=${encodeURIComponent(source.operationId)}`}>
        <span data-testid="grant-source">
          {t('config.users.rights.copiedFrom', { user: userName(source.sourceUser) })}
        </span>
      </TabLink>
    );
  }
  if (source.kind === 'directoryMapping') {
    return (
      <span data-testid="grant-source">{t('config.users.rights.directoryMapping', { group: source.groupDn })}</span>
    );
  }
  return <span data-testid="grant-source">{t('config.users.rights.manual')}</span>;
}

const sameGrant = (a: GrantRecord, b: GrantRecord) => (a.id !== null && b.id !== null ? a.id === b.id : a === b);

/**
 * A user's grants grouped by permission family (UIF §10): label, scope, schedule, constraints, source; add and edit
 * through `GrantDialog`. Saves the whole list (draft entry or quick edit `PUT /users/{id}/grants`); an escalation
 * refusal shows next to the grant it is about. Read-only for one's own rights and without `config.rights.edit`.
 */
export function RightsEditor(props: { userId: string; readOnly: boolean; readOnlyReason?: string }) {
  const t = useT('app');
  const text = usePermissionText();
  const errorText = useErrorText();
  const scopeText = useScopeText();
  const catalogue = usePermissionCatalogue();
  const object = useDraftObject(grantsType, props.userId);
  const save = useObjectSave(grantsType, props.userId);
  const [working, setWorking] = useState<GrantRecord[] | undefined>(undefined);
  const [error, setError] = useState<unknown>(undefined);
  const [saving, setSaving] = useState(false);
  const [conflict, setConflict] = useState(false);
  const [dialog, setDialog] = useState<{ grant?: GrantRecord } | undefined>(undefined);
  const stored = (object.data?.content?.['grants'] as GrantRecord[] | undefined) ?? [];
  const grants = working ?? stored;
  const permissions = useMemo(() => catalogue.data ?? [], [catalogue.data]);
  const byCode = useMemo(() => new Map(permissions.map((p) => [p.code, p])), [permissions]);
  const families = useMemo(() => {
    const grouped = new Map<string, GrantRecord[]>();
    for (const grant of grants) {
      const family = byCode.get(grant.permission)?.family ?? '';
      grouped.set(family, [...(grouped.get(family) ?? []), grant]);
    }
    return [...grouped].sort(([a], [b]) => a.localeCompare(b));
  }, [grants, byCode]);
  const escalation =
    error instanceof ApiError && error.code === 'rights.escalation.denied'
      ? String(error.args['permission'])
      : undefined;

  const commit = async (next: GrantRecord[]) => {
    setWorking(next);
    setError(undefined);
    setConflict(false);
    setSaving(true);
    try {
      const outcome = await save({ grants: next }, 'update', object.data?.baseVersion ?? 0);
      // Somebody else changed the grants: theirs are shown, this change is to be made again on top of them.
      setConflict(outcome.kind === 'conflict');
      setWorking(undefined);
      await object.refetch();
    } catch (failure) {
      setError(failure);
    } finally {
      setSaving(false);
    }
  };
  const editable = !props.readOnly;

  return (
    <div className="flex flex-col gap-3" data-testid="rights-editor">
      {props.readOnly && props.readOnlyReason !== undefined ? (
        <p role="note" className="text-sm text-wp-text-muted" data-testid="rights-read-only">
          {props.readOnlyReason}
        </p>
      ) : null}
      {object.error === null ? null : <PageError error={object.error} />}
      {error !== undefined && escalation === undefined ? <PageError error={error} /> : null}
      {conflict ? (
        <p role="alert" className="text-sm" data-testid="rights-conflict">
          {t('config.users.rights.conflict')}
        </p>
      ) : null}
      {editable ? (
        <div className="flex gap-2">
          <button
            type="button"
            className={primaryButtonClass}
            disabled={saving || permissions.length === 0}
            onClick={() => {
              setDialog({});
            }}
          >
            {t('config.users.rights.add')}
          </button>
          {working === undefined ? null : (
            <button
              type="button"
              className={buttonClass}
              onClick={() => {
                setWorking(undefined);
                setError(undefined);
              }}
            >
              {t('config.users.rights.discard')}
            </button>
          )}
        </div>
      ) : null}
      {object.data !== undefined && grants.length === 0 ? (
        <p className="text-sm text-wp-text-muted">{t('config.users.rights.none')}</p>
      ) : null}
      {families.map(([family, list]) => (
        <details key={family} open className="rounded border border-wp-border" data-family={family}>
          <summary className="cursor-pointer px-2 py-1 font-medium">
            {family === '' ? t('config.users.rights.otherFamily') : text.family(family)}
          </summary>
          <ul className="flex flex-col">
            {list.map((grant, index) => {
              const permission = byCode.get(grant.permission);
              const refused = escalation === grant.permission;
              return (
                <li
                  key={grant.id ?? `new-${String(index)}`}
                  className="flex flex-col gap-1 border-t border-wp-border px-2 py-1 text-sm"
                  data-testid={`grant-${grant.permission}`}
                >
                  <div className="flex flex-wrap items-center gap-2">
                    <span className="font-medium">{text.label(permission ?? grant.permission)}</span>
                    <span className="text-wp-text-muted" data-testid="grant-scope">
                      {scopeText(grant.scope)}
                    </span>
                    {grant.schedule === null ? null : (
                      <span className={chipClass}>
                        {t('config.users.rights.scheduled', { calendar: grant.schedule })}
                      </span>
                    )}
                    <ConstraintChips constraints={grant.constraints} />
                    <span className="ms-auto text-xs">
                      <SourceCell grant={grant} />
                    </span>
                    {editable ? (
                      <>
                        <button
                          type="button"
                          className={buttonClass}
                          aria-label={t('config.users.rights.editNamed', {
                            permission: text.label(permission ?? grant.permission),
                          })}
                          onClick={() => {
                            setDialog({ grant });
                          }}
                        >
                          {t('config.users.rights.edit')}
                        </button>
                        <button
                          type="button"
                          className={buttonClass}
                          aria-label={t('config.users.rights.removeNamed', {
                            permission: text.label(permission ?? grant.permission),
                          })}
                          onClick={() => void commit(grants.filter((other) => !sameGrant(other, grant)))}
                        >
                          {t('config.users.rights.remove')}
                        </button>
                      </>
                    ) : null}
                  </div>
                  {refused ? (
                    <p role="alert" className="text-wp-state-alarm-fg" data-testid="escalation-error">
                      {errorText(error).title}
                    </p>
                  ) : null}
                </li>
              );
            })}
          </ul>
        </details>
      ))}
      {dialog === undefined ? null : (
        <GrantDialog
          permissions={permissions}
          {...(dialog.grant === undefined ? {} : { grant: dialog.grant })}
          onClose={() => {
            setDialog(undefined);
          }}
          onSave={(grant) => {
            const edited = dialog.grant;
            setDialog(undefined);
            void commit(
              edited === undefined
                ? [...grants, grant]
                : grants.map((other) => (sameGrant(other, edited) ? grant : other)),
            );
          }}
        />
      )}
    </div>
  );
}

/**
 * Effective rights (UIF §10, RGT §12): pick a permission and optionally a device → the decision, its constraints and
 * why each grant matched or not (`GET /users/{id}/effective`).
 */
export function EffectiveRightsInspector(props: { userId: string }) {
  const t = useT('app');
  const text = usePermissionText();
  const users = useUsersApi();
  const registry = useRegistryApi();
  const scopeText = useScopeText();
  const errorText = useErrorText();
  const catalogue = usePermissionCatalogue().data ?? [];
  const [permission, setPermission] = useState('');
  const [search, setSearch] = useState('');
  const [device, setDevice] = useState('');
  const devices = useQuery({
    queryKey: ['users', 'inspectorDevices', search],
    queryFn: () => registry.devices({ text: search }, { limit: 50 }),
  });
  const selected: PermissionRecord | undefined = catalogue.find((p) => p.code === permission);
  const deviceScoped = selected?.scopeKind === 'Devices' || selected?.scopeKind === 'Locations';
  const effective = useQuery({
    queryKey: usersKeys.effective(props.userId, permission, deviceScoped ? device : ''),
    queryFn: () => users.effective(props.userId, permission, deviceScoped ? device : undefined),
    enabled: permission !== '',
    retry: false,
  });
  return (
    <section className="flex flex-col gap-2" aria-label={t('config.users.inspector.title')} data-testid="inspector">
      <h3 className="font-medium">{t('config.users.inspector.title')}</h3>
      <label className="flex flex-col gap-1 text-sm">
        {t('config.users.inspector.permission')}
        <select
          className={fieldClass}
          value={permission}
          onChange={(event) => {
            setPermission(event.target.value);
          }}
        >
          <option value="">{t('config.users.inspector.pick')}</option>
          {catalogue.map((p) => (
            <option key={p.code} value={p.code}>
              {text.label(p)}
            </option>
          ))}
        </select>
      </label>
      {deviceScoped ? (
        <div className="flex gap-2">
          <label className="flex flex-1 flex-col gap-1 text-sm">
            {t('config.users.inspector.searchDevice')}
            <input
              type="search"
              className={fieldClass}
              value={search}
              onChange={(event) => {
                setSearch(event.target.value);
              }}
            />
          </label>
          <label className="flex flex-1 flex-col gap-1 text-sm">
            {t('config.users.inspector.device')}
            <select
              className={fieldClass}
              value={device}
              onChange={(event) => {
                setDevice(event.target.value);
              }}
            >
              <option value="">{t('config.users.inspector.anyDevice')}</option>
              {(devices.data?.items ?? []).map((d) => (
                <option key={d.id} value={d.id}>
                  {d.displayName}
                </option>
              ))}
            </select>
          </label>
          <MoreFound more={devices.data?.nextCursor != null} />
        </div>
      ) : null}
      {effective.error === null ? null : (
        <p role="alert" className="text-wp-state-alarm-fg">
          {errorText(effective.error).title}
        </p>
      )}
      {effective.data === undefined ? null : (
        <div className="flex flex-col gap-2" data-testid="inspector-result">
          <p
            className={
              effective.data.allowed ? 'font-medium text-wp-state-normal-fg' : 'font-medium text-wp-state-alarm-fg'
            }
            data-testid="decision"
            data-allowed={effective.data.allowed}
          >
            {effective.data.allowed ? t('config.users.inspector.allowed') : t('config.users.inspector.denied')}
          </p>
          {effective.data.allowed ? <ConstraintChips constraints={effective.data.constraints} /> : null}
          <ul className="flex flex-col gap-1 text-sm" data-testid="explanation">
            {effective.data.explanation.map((item, index) => (
              <li key={item.grant.id ?? String(index)} data-matched={item.matched}>
                <span className="font-medium">{text.label(item.grant.permission)}</span>{' '}
                <span className="text-wp-text-muted">{scopeText(item.grant.scope)}</span>{' '}
                <span>{t(`config.users.inspector.reasons.${item.reason}`)}</span>
              </li>
            ))}
          </ul>
          {effective.data.explanation.length === 0 ? (
            <p className="text-sm text-wp-text-muted">{t('config.users.inspector.noGrant')}</p>
          ) : null}
        </div>
      )}
    </section>
  );
}
