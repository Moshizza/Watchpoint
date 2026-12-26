import { useT } from '@watchpoint/i18n';
import { useId, useMemo, useState } from 'react';
import { useLocationPaths, useNameText, useServerRecords, useTagRecords } from '../registry/queries.ts';
import { buttonClass, Dialog, primaryButtonClass } from '../shared/Dialog.tsx';
import { usePermissionText } from './queries.ts';
import type { GrantConstraints, GrantRecord, GrantScope, PermissionRecord } from './usersApi.ts';

const fieldClass = 'rounded border border-wp-border bg-wp-surface px-2 py-1 text-sm';

/** Scope fields the permission's scope kind allows (RGT §6): `None`/`System` grant everything only. */
export function scopeFieldsFor(scopeKind: string): (keyof GrantScope)[] {
  switch (scopeKind) {
    case 'Devices':
      return ['locations', 'sites', 'servers', 'devices', 'categories', 'types', 'tagsAny', 'tagsExclude'];
    case 'Locations':
      return ['locations', 'sites'];
    default:
      return [];
  }
}

/** Constraint kind (catalogue) → the constraint fields it allows. */
const constraintFields: Record<string, (keyof GrantConstraints)[]> = {
  RequireReason: ['requireReason'],
  RequireFourEyes: ['requireFourEyes'],
  RequireStepUp: ['requireStepUp'],
  MaxDuration: ['maxDurationSeconds'],
  PriorityRange: ['priorityMin', 'priorityMax'],
  ClientKinds: ['clientKinds'],
  MaxLookback: ['maxLookbackSeconds'],
  PtzPriority: ['ptzPriority'],
};

/** Client kinds a grant may be restricted to (IDN `ClientKind`). */
export const clientKinds = ['desktop', 'web', 'mobile', 'api'] as const;

const list = (value: string): string[] =>
  value
    .split(',')
    .map((part) => part.trim())
    .filter((part) => part !== '');

/** Drops what the permission does not allow and empty lists: the server refuses lists with `everything`. */
export function normalizeGrant(grant: GrantRecord, permission: PermissionRecord | undefined): GrantRecord {
  const allowedScope = scopeFieldsFor(permission?.scopeKind ?? 'None');
  const scope: GrantScope = { everything: grant.scope.everything || allowedScope.length === 0 };
  if (!scope.everything) {
    for (const field of allowedScope) {
      const value = grant.scope[field];
      if (Array.isArray(value) && value.length > 0) {
        (scope as unknown as Record<string, unknown>)[field] = value;
      }
    }
  }
  const allowed = new Set((permission?.constraints ?? []).flatMap((kind) => constraintFields[kind] ?? []));
  const constraints: GrantConstraints = {};
  for (const [key, value] of Object.entries(grant.constraints ?? {}) as [keyof GrantConstraints, unknown][]) {
    if (allowed.has(key) && value !== null && value !== undefined && value !== false && value !== '') {
      if (!Array.isArray(value) || value.length > 0) {
        (constraints as Record<string, unknown>)[key] = value;
      }
    }
  }
  return {
    ...grant,
    scope,
    schedule: grant.schedule === null || grant.schedule.trim() === '' ? null : grant.schedule.trim(),
    constraints: Object.keys(constraints).length === 0 ? null : constraints,
  };
}

/** Permission tree: family → permissions, with descriptions; sensitive permissions carry a warning. */
function PermissionTree(props: { permissions: PermissionRecord[]; value: string; onChange(code: string): void }) {
  const t = useT('app');
  const text = usePermissionText();
  const idPrefix = useId();
  const families = useMemo(() => {
    const byFamily = new Map<string, PermissionRecord[]>();
    for (const permission of props.permissions) {
      byFamily.set(permission.family, [...(byFamily.get(permission.family) ?? []), permission]);
    }
    return [...byFamily];
  }, [props.permissions]);
  return (
    <div
      role="tree"
      aria-label={t('config.users.grant.permission')}
      className="max-h-64 overflow-auto rounded border border-wp-border p-1"
    >
      {families.map(([family, permissions]) => (
        <div key={family} role="treeitem" aria-expanded="true" aria-selected="false" aria-label={text.family(family)}>
          <div className="px-1 text-xs font-semibold uppercase text-wp-text-muted">{text.family(family)}</div>
          <div role="group">
            {permissions.map((permission) => (
              <div
                key={permission.code}
                role="treeitem"
                aria-selected={props.value === permission.code}
                className="flex items-start gap-2 px-2 py-1 text-sm"
              >
                <input
                  id={`${idPrefix}-${permission.code}`}
                  type="radio"
                  name="grant-permission"
                  value={permission.code}
                  checked={props.value === permission.code}
                  onChange={() => {
                    props.onChange(permission.code);
                  }}
                />
                <label htmlFor={`${idPrefix}-${permission.code}`} className="flex flex-col">
                  <span>
                    {text.label(permission)}
                    {permission.sensitive ? (
                      <span
                        className="ms-2 text-xs text-wp-state-alarm-fg"
                        data-testid={`sensitive-${permission.code}`}
                      >
                        {t('config.users.grant.sensitive')}
                      </span>
                    ) : null}
                  </span>
                  <span className="text-xs text-wp-text-muted">{text.description(permission)}</span>
                </label>
              </div>
            ))}
          </div>
        </div>
      ))}
    </div>
  );
}

function MultiSelect(props: {
  label: string;
  options: { value: string; label: string }[];
  value: string[];
  onChange(value: string[]): void;
}) {
  return (
    <label className="flex flex-col gap-1 text-sm">
      {props.label}
      <select
        multiple
        className={fieldClass}
        value={props.value}
        onChange={(event) => {
          props.onChange([...event.target.selectedOptions].map((option) => option.value));
        }}
      >
        {props.options.map((option) => (
          <option key={option.value} value={option.value}>
            {option.label}
          </option>
        ))}
      </select>
    </label>
  );
}

function ListInput(props: { label: string; value: string[] | null | undefined; onChange(value: string[]): void }) {
  const [text, setText] = useState((props.value ?? []).join(', '));
  return (
    <label className="flex flex-col gap-1 text-sm">
      {props.label}
      <input
        className={fieldClass}
        value={text}
        onChange={(event) => {
          setText(event.target.value);
          props.onChange(list(event.target.value));
        }}
      />
    </label>
  );
}

/** Scope builder: the kinds the permission allows (RGT §6), references picked from the registry. */
export function ScopeFields(props: { scopeKind: string; value: GrantScope; onChange(scope: GrantScope): void }) {
  const t = useT('app');
  const name = useNameText();
  const paths = useLocationPaths();
  const servers = useServerRecords().data ?? [];
  const tags = useTagRecords().data ?? [];
  const fields = scopeFieldsFor(props.scopeKind);
  const set = (field: keyof GrantScope, value: string[]) => {
    props.onChange({ ...props.value, [field]: value });
  };
  const locations = [...paths]
    .map(([value, label]) => ({ value, label }))
    .sort((a, b) => a.label.localeCompare(b.label));
  const tagOptions = tags.map((tag) => ({ value: tag.id, label: name(tag.name) }));
  if (fields.length === 0) {
    return <p className="text-sm text-wp-text-muted">{t('config.users.grant.scopeEverythingOnly')}</p>;
  }
  return (
    <fieldset className="flex flex-col gap-2" data-testid="scope-fields">
      <legend className="text-sm font-medium">{t('config.users.grant.scope')}</legend>
      <label className="flex items-center gap-2 text-sm">
        <input
          type="checkbox"
          checked={props.value.everything}
          onChange={(event) => {
            props.onChange({ ...props.value, everything: event.target.checked });
          }}
        />
        {t('config.users.grant.everything')}
      </label>
      {props.value.everything
        ? null
        : fields.map((field) => {
            const label = t(`config.users.grant.scopeKinds.${field}`);
            const value = props.value[field];
            const current = Array.isArray(value) ? value : [];
            if (field === 'locations' || field === 'sites') {
              return (
                <MultiSelect
                  key={field}
                  label={label}
                  options={locations}
                  value={current}
                  onChange={(next) => {
                    set(field, next);
                  }}
                />
              );
            }
            if (field === 'servers') {
              return (
                <MultiSelect
                  key={field}
                  label={label}
                  options={servers.map((server) => ({
                    value: server.id,
                    label: typeof server.displayName === 'string' ? server.displayName : name(server.displayName),
                  }))}
                  value={current}
                  onChange={(next) => {
                    set(field, next);
                  }}
                />
              );
            }
            if (field === 'tagsAny' || field === 'tagsExclude') {
              return (
                <MultiSelect
                  key={field}
                  label={label}
                  options={tagOptions}
                  value={current}
                  onChange={(next) => {
                    set(field, next);
                  }}
                />
              );
            }
            return (
              <ListInput
                key={field}
                label={label}
                value={current}
                onChange={(next) => {
                  set(field, next);
                }}
              />
            );
          })}
    </fieldset>
  );
}

/** Constraints the permission's definition allows (RGT §6), nothing else. */
function ConstraintFields(props: {
  allowed: string[];
  value: GrantConstraints;
  onChange(value: GrantConstraints): void;
}) {
  const t = useT('app');
  const fields = props.allowed.flatMap((kind) => constraintFields[kind] ?? []);
  if (fields.length === 0) {
    return null;
  }
  const set = (field: keyof GrantConstraints, value: unknown) => {
    props.onChange({ ...props.value, [field]: value });
  };
  const number = (field: keyof GrantConstraints) => (
    <label key={field} className="flex items-center justify-between gap-2 text-sm">
      {t(`config.users.grant.constraints.${field}`)}
      <input
        type="number"
        className={fieldClass}
        value={typeof props.value[field] === 'number' ? String(props.value[field]) : ''}
        onChange={(event) => {
          set(field, event.target.value === '' ? null : Number(event.target.value));
        }}
      />
    </label>
  );
  return (
    <fieldset className="flex flex-col gap-2" data-testid="constraint-fields">
      <legend className="text-sm font-medium">{t('config.users.grant.constraintsTitle')}</legend>
      {fields.map((field) => {
        if (field === 'requireReason' || field === 'requireFourEyes' || field === 'requireStepUp') {
          return (
            <label key={field} className="flex items-center gap-2 text-sm">
              <input
                type="checkbox"
                checked={props.value[field] === true}
                onChange={(event) => {
                  set(field, event.target.checked);
                }}
              />
              {t(`config.users.grant.constraints.${field}`)}
            </label>
          );
        }
        if (field === 'clientKinds') {
          const current = props.value.clientKinds ?? [];
          return (
            <fieldset key={field} className="flex flex-wrap items-center gap-2 text-sm">
              <legend>{t('config.users.grant.constraints.clientKinds')}</legend>
              {clientKinds.map((kind) => (
                <label key={kind} className="flex items-center gap-1">
                  <input
                    type="checkbox"
                    checked={current.includes(kind)}
                    onChange={(event) => {
                      set(
                        'clientKinds',
                        event.target.checked ? [...current, kind] : current.filter((other) => other !== kind),
                      );
                    }}
                  />
                  {t(`config.users.clientKinds.${kind}`)}
                </label>
              ))}
            </fieldset>
          );
        }
        return number(field);
      })}
    </fieldset>
  );
}

const emptyGrant: GrantRecord = {
  id: null,
  permission: '',
  scope: { everything: true },
  schedule: null,
  constraints: null,
  sourceJson: null,
};

/**
 * Adds or edits a grant (UIF §10): permission tree with sensitive warnings, scope kinds allowed by the permission,
 * schedule calendar and the constraints the definition allows.
 */
export function GrantDialog(props: {
  permissions: PermissionRecord[];
  grant?: GrantRecord;
  onSave(grant: GrantRecord): void;
  onClose(): void;
}) {
  const t = useT('app');
  const [grant, setGrant] = useState<GrantRecord>(props.grant ?? emptyGrant);
  const permission = props.permissions.find((candidate) => candidate.code === grant.permission);
  const save = () => {
    props.onSave(normalizeGrant(grant, permission));
  };
  return (
    <Dialog
      title={props.grant === undefined ? t('config.users.grant.addTitle') : t('config.users.grant.editTitle')}
      onClose={props.onClose}
      testId="grant-dialog"
      wide
      footer={
        <>
          <button type="button" className={buttonClass} onClick={props.onClose}>
            {t('dialog.cancel')}
          </button>
          <button type="button" className={primaryButtonClass} disabled={permission === undefined} onClick={save}>
            {t('config.users.grant.apply')}
          </button>
        </>
      }
    >
      {props.grant === undefined ? (
        <PermissionTree
          permissions={props.permissions}
          value={grant.permission}
          onChange={(code) => {
            setGrant({ ...grant, permission: code, constraints: null });
          }}
        />
      ) : null}
      {permission?.sensitive === true ? (
        <p role="alert" className="text-sm text-wp-state-alarm-fg" data-testid="sensitive-warning">
          {t('config.users.grant.sensitiveWarning')}
        </p>
      ) : null}
      {permission === undefined ? null : (
        <>
          <ScopeFields
            scopeKind={permission.scopeKind}
            value={grant.scope}
            onChange={(scope) => {
              setGrant({ ...grant, scope });
            }}
          />
          <label className="flex flex-col gap-1 text-sm">
            {t('config.users.grant.schedule')}
            <input
              className={fieldClass}
              value={grant.schedule ?? ''}
              placeholder={t('config.users.grant.always')}
              onChange={(event) => {
                setGrant({ ...grant, schedule: event.target.value });
              }}
            />
          </label>
          <ConstraintFields
            allowed={permission.constraints}
            value={grant.constraints ?? {}}
            onChange={(constraints) => {
              setGrant({ ...grant, constraints });
            }}
          />
        </>
      )}
    </Dialog>
  );
}
