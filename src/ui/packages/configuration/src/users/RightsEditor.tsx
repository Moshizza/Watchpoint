import { useQuery } from '@tanstack/react-query';
import { ApiError } from '@watchpoint/api-client';
import { useT } from '@watchpoint/i18n';
import { MoreFound, TabLink, useErrorText } from '@watchpoint/operation';
import { Badge, Button, Card, Field, Message, Select, TextInput } from '@watchpoint/ui';
import { CircleCheck, CircleX } from 'lucide-react';
import { useMemo, useState } from 'react';
import { useDraftObject, useObjectSave } from '../forms/useDraftObject.ts';
import { useLocationPaths, useNameText, useRegistryApi, useTagRecords } from '../registry/queries.ts';
import { PageError } from '../shared/ConfigPage.tsx';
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
        <Badge key={chip}>{chip}</Badge>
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
        <Message tone="error" testId="rights-conflict">
          {t('config.users.rights.conflict')}
        </Message>
      ) : null}
      {editable ? (
        <div className="flex gap-2">
          <Button
            variant="primary"
            disabled={saving || permissions.length === 0}
            onClick={() => {
              setDialog({});
            }}
          >
            {t('config.users.rights.add')}
          </Button>
          {working === undefined ? null : (
            <Button
              onClick={() => {
                setWorking(undefined);
                setError(undefined);
              }}
            >
              {t('config.users.rights.discard')}
            </Button>
          )}
        </div>
      ) : null}
      {object.data !== undefined && grants.length === 0 ? (
        <p className="text-sm text-wp-text-muted">{t('config.users.rights.none')}</p>
      ) : null}
      {families.map(([family, list]) => (
        <details key={family} open className="rounded border border-wp-border bg-wp-surface" data-family={family}>
          <summary className="cursor-pointer px-3 py-2 text-sm font-semibold">
            {family === '' ? t('config.users.rights.otherFamily') : text.family(family)}
          </summary>
          <ul className="flex flex-col">
            {list.map((grant, index) => {
              const permission = byCode.get(grant.permission);
              const refused = escalation === grant.permission;
              return (
                <li
                  key={grant.id ?? `new-${String(index)}`}
                  className="flex flex-col gap-1 border-t border-wp-border px-3 py-2 text-sm"
                  data-testid={`grant-${grant.permission}`}
                >
                  <div className="flex flex-wrap items-center gap-2">
                    <span className="font-semibold">{text.label(permission ?? grant.permission)}</span>
                    <span className="text-wp-text-muted" data-testid="grant-scope">
                      {scopeText(grant.scope)}
                    </span>
                    {grant.schedule === null ? null : (
                      <Badge>{t('config.users.rights.scheduled', { calendar: grant.schedule })}</Badge>
                    )}
                    <ConstraintChips constraints={grant.constraints} />
                    <span className="ms-auto">
                      <SourceCell grant={grant} />
                    </span>
                    {editable ? (
                      <>
                        <Button
                          size="sm"
                          aria-label={t('config.users.rights.editNamed', {
                            permission: text.label(permission ?? grant.permission),
                          })}
                          onClick={() => {
                            setDialog({ grant });
                          }}
                        >
                          {t('config.users.rights.edit')}
                        </Button>
                        <Button
                          size="sm"
                          aria-label={t('config.users.rights.removeNamed', {
                            permission: text.label(permission ?? grant.permission),
                          })}
                          onClick={() => void commit(grants.filter((other) => !sameGrant(other, grant)))}
                        >
                          {t('config.users.rights.remove')}
                        </Button>
                      </>
                    ) : null}
                  </div>
                  {refused ? (
                    <Message tone="error" testId="escalation-error">
                      {errorText(error).title}
                    </Message>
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
    <div data-testid="inspector">
      <Card title={t('config.users.inspector.title')}>
        <Field label={t('config.users.inspector.permission')}>
          <Select
            size="sm"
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
          </Select>
        </Field>
        {deviceScoped ? (
          <div className="flex gap-2">
            <Field label={t('config.users.inspector.searchDevice')} className="flex-1">
              <TextInput
                type="search"
                size="sm"
                value={search}
                onChange={(event) => {
                  setSearch(event.target.value);
                }}
              />
            </Field>
            <Field label={t('config.users.inspector.device')} className="flex-1">
              <Select
                size="sm"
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
              </Select>
            </Field>
            <MoreFound more={devices.data?.nextCursor != null} />
          </div>
        ) : null}
        {effective.error === null ? null : <Message tone="error">{errorText(effective.error).title}</Message>}
        {effective.data === undefined ? null : (
          <div className="flex flex-col gap-2" data-testid="inspector-result">
            <p
              className="flex items-center gap-1.5 text-sm font-semibold"
              data-testid="decision"
              data-allowed={effective.data.allowed}
            >
              {effective.data.allowed ? (
                <CircleCheck className="size-4" aria-hidden="true" />
              ) : (
                <CircleX className="size-4" aria-hidden="true" />
              )}
              {effective.data.allowed ? t('config.users.inspector.allowed') : t('config.users.inspector.denied')}
            </p>
            {effective.data.allowed ? <ConstraintChips constraints={effective.data.constraints} /> : null}
            <ul className="flex flex-col gap-1 text-sm" data-testid="explanation">
              {effective.data.explanation.map((item, index) => (
                <li key={item.grant.id ?? String(index)} data-matched={item.matched}>
                  <span className="font-semibold">{text.label(item.grant.permission)}</span>{' '}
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
      </Card>
    </div>
  );
}
