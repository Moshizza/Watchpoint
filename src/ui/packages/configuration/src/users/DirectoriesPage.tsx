import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { ApiError } from '@watchpoint/api-client';
import { useT } from '@watchpoint/i18n';
import { TabLink, useTabs } from '@watchpoint/operation';
import { ConfirmDialog } from '@watchpoint/ui';
import { createContext, useContext, useEffect, useId, useRef, useState, type ReactNode } from 'react';
import { useParams } from 'react-router';
import { useLeaveGuard } from '../forms/useLeaveGuard.tsx';
import { ConfigPage, PageError } from '../shared/ConfigPage.tsx';
import { buttonClass, primaryButtonClass } from '../shared/Dialog.tsx';
import { useCodeText } from '../shared/problems.ts';
import { configPermissions } from '../shared/routes.ts';
import { usePermission } from '../shared/usePermission.ts';
import { usersEdit } from './GroupsEditor.tsx';
import { ProviderTest } from './ProviderTest.tsx';
import {
  defaultClaims,
  directoryPresets,
  membershipModes,
  newLdap,
  newProvider,
  providerKeys,
  tlsModes,
  useProvidersApi,
  type GroupMapping,
  type LdapSettings,
  type OidcSettings,
  type ProviderFields,
  type ProviderRecord,
} from './providersApi.ts';
import { useAllUsers, useGroupRecords } from './queries.ts';
import { isTemplate, useIsAdministrator } from './usersApi.ts';

const pagePath = '/config/directories';
const fieldClass = 'rounded border border-wp-border bg-wp-surface px-2 py-1 text-sm';

/** Providers decide who may sign in: only an administrator changes them (IDN §8); the server checks it again. */
function useMayEdit(): boolean {
  const administrator = useIsAdministrator();
  return usePermission(usersEdit).allowed && administrator;
}

/** `/config/directories`: the directories and sign-on providers people sign in with (IDN §8, §9). */
export function DirectoriesPage() {
  const t = useT('app');
  const api = useProvidersApi();
  const view = usePermission(configPermissions.usersView).allowed;
  const list = useQuery({ queryKey: providerKeys.list, queryFn: () => api.list(), enabled: view });
  const edit = useMayEdit();
  return (
    <ConfigPage
      path={pagePath}
      title={t('config.sections.directories')}
      error={list.error ?? undefined}
      toolbar={
        edit ? (
          <>
            <TabLink to={`${pagePath}/new-ldap`} className={primaryButtonClass}>
              {t('config.users.directories.newLdap')}
            </TabLink>
            <TabLink to={`${pagePath}/new-oidc`} className={buttonClass}>
              {t('config.users.directories.newOidc')}
            </TabLink>
          </>
        ) : null
      }
    >
      {list.data === undefined ? null : list.data.length === 0 ? (
        <p className="text-wp-text-muted">{t('config.users.directories.none')}</p>
      ) : (
        <table className="w-full text-sm" data-testid="directories">
          <thead>
            <tr>
              {(['name', 'kind', 'address', 'enabled'] as const).map((column) => (
                <th key={column} scope="col" className="text-start">
                  {t(`config.users.directories.${column}`)}
                </th>
              ))}
            </tr>
          </thead>
          <tbody>
            {list.data.map((provider) => (
              <tr key={provider.id}>
                <td>
                  <TabLink to={`${pagePath}/${provider.id}`}>
                    <bdi>{provider.name}</bdi>
                  </TabLink>
                </td>
                <td>{t(`config.users.directories.kinds.${provider.kind}`)}</td>
                <td>
                  <bdi dir="ltr">{provider.ldap?.servers.join(', ') ?? provider.oidc?.issuer ?? ''}</bdi>
                </td>
                <td>{t(`config.users.directories.${provider.enabled ? 'yes' : 'no'}`)}</td>
              </tr>
            ))}
          </tbody>
        </table>
      )}
    </ConfigPage>
  );
}

const FormContext = createContext<{ readOnly: boolean; errors: ReadonlyMap<string, string> }>({
  readOnly: true,
  errors: new Map(),
});

/** A labelled field with what the server says about it: `path` is the JSON pointer of the body. */
function Field(props: {
  label: string;
  path: string;
  hint?: string;
  children(id: string, describedBy: string): ReactNode;
}) {
  const id = useId();
  const { errors } = useContext(FormContext);
  const error = errors.get(props.path);
  return (
    <div className="flex flex-col gap-1 text-sm">
      <label htmlFor={id}>{props.label}</label>
      {props.children(id, `${id}-hint`)}
      <span id={`${id}-hint`} className="text-xs">
        {props.hint === undefined ? null : <span className="text-wp-text-muted">{props.hint}</span>}
        {error === undefined ? null : (
          <span role="alert" className="block text-wp-state-alarm-fg">
            {error}
          </span>
        )}
      </span>
    </div>
  );
}

function TextField(props: {
  label: string;
  path: string;
  hint?: string;
  value: string;
  /** Technical text (addresses, DNs, filters) is written from left to right in every language. */
  technical?: boolean;
  rows?: number;
  type?: 'text' | 'password' | 'number';
  /** Something about the part it is in was refused. */
  invalid?: boolean;
  onChange(value: string): void;
}) {
  const { readOnly, errors } = useContext(FormContext);
  return (
    <Field label={props.label} path={props.path} {...(props.hint === undefined ? {} : { hint: props.hint })}>
      {(id, describedBy) => {
        const common = {
          id,
          'aria-describedby': describedBy,
          'aria-invalid': errors.has(props.path) || props.invalid === true,
          className: fieldClass,
          value: props.value,
          readOnly,
          ...(props.technical === true ? { dir: 'ltr' as const, spellCheck: false } : {}),
          onChange: (event: { target: { value: string } }) => {
            props.onChange(event.target.value);
          },
        };
        return props.rows === undefined ? (
          <input
            {...common}
            type={props.type ?? 'text'}
            {...(props.type === 'password' ? { autoComplete: 'new-password' } : {})}
          />
        ) : (
          <textarea {...common} rows={props.rows} />
        );
      }}
    </Field>
  );
}

function Choice<T extends string>(props: {
  label: string;
  path: string;
  hint?: string;
  value: T;
  options: readonly { value: T; label: string }[];
  onChange(value: T): void;
}) {
  const { readOnly } = useContext(FormContext);
  return (
    <Field label={props.label} path={props.path} {...(props.hint === undefined ? {} : { hint: props.hint })}>
      {(id, describedBy) => (
        <select
          id={id}
          aria-describedby={describedBy}
          className={fieldClass}
          value={props.value}
          disabled={readOnly}
          onChange={(event) => {
            props.onChange(event.target.value as T);
          }}
        >
          {props.options.map((option) => (
            <option key={option.value} value={option.value}>
              {option.label}
            </option>
          ))}
        </select>
      )}
    </Field>
  );
}

function Check(props: { label: string; checked: boolean; onChange(checked: boolean): void }) {
  const { readOnly } = useContext(FormContext);
  return (
    <label className="flex items-center gap-2 text-sm">
      <input
        type="checkbox"
        checked={props.checked}
        disabled={readOnly}
        onChange={(event) => {
          props.onChange(event.target.checked);
        }}
      />
      {props.label}
    </label>
  );
}

function Part(props: { title: string; children: ReactNode }) {
  return (
    <fieldset className="flex flex-col gap-3 rounded border border-wp-border p-3">
      <legend className="px-1 text-sm font-semibold">{props.title}</legend>
      {props.children}
    </fieldset>
  );
}

const orNull = (text: string) => (text.trim() === '' ? null : text);

function LdapFields(props: { value: LdapSettings; secret: ReactNode; onChange(value: LdapSettings): void }) {
  const t = useT('app');
  const { readOnly } = useContext(FormContext);
  const { value, onChange } = props;
  const label = (key: string) => t(`config.users.directories.ldap.${key}`);
  const attributes = value.attributes ?? { ...directoryPresets.openLdap.attributes, uniqueId: 'objectGUID' };
  return (
    <>
      <Part title={label('connection')}>
        <TextField
          label={label('servers')}
          hint={label('serversHint')}
          path="/ldap/servers"
          technical
          rows={2}
          value={value.servers.join('\n')}
          onChange={(text) => {
            onChange({ ...value, servers: text === '' ? [] : text.split('\n') });
          }}
        />
        <Choice
          label={label('tls')}
          path="/ldap/tls"
          value={value.tls}
          options={tlsModes.map((mode) => ({ value: mode, label: label(`tlsModes.${mode}`) }))}
          onChange={(tls) => {
            onChange({ ...value, tls, allowInsecure: tls === 'none' && value.allowInsecure });
          }}
        />
        {value.tls === 'none' ? (
          <Check
            label={label('allowInsecure')}
            checked={value.allowInsecure}
            onChange={(allowInsecure) => {
              onChange({ ...value, allowInsecure });
            }}
          />
        ) : (
          <>
            <TextField
              label={label('ca')}
              hint={label('caHint')}
              path="/ldap/caCertificatePem"
              technical
              rows={3}
              value={value.caCertificatePem ?? ''}
              onChange={(text) => {
                onChange({ ...value, caCertificatePem: orNull(text) });
              }}
            />
            <TextField
              label={label('pin')}
              hint={label('pinHint')}
              path="/ldap/certificatePin"
              technical
              value={value.certificatePin ?? ''}
              onChange={(text) => {
                onChange({ ...value, certificatePin: orNull(text) });
              }}
            />
          </>
        )}
        <TextField
          label={label('bindDn')}
          hint={label('bindDnHint')}
          path="/ldap/bindDn"
          technical
          value={value.bindDn}
          onChange={(bindDn) => {
            onChange({ ...value, bindDn });
          }}
        />
        {props.secret}
      </Part>
      <Part title={label('people')}>
        {readOnly ? null : (
          <div className="flex flex-wrap items-center gap-2 text-sm">
            <span>{label('fillFor')}</span>
            {(['activeDirectory', 'openLdap'] as const).map((preset) => (
              <button
                key={preset}
                type="button"
                className={buttonClass}
                onClick={() => {
                  onChange({ ...value, ...directoryPresets[preset] });
                }}
              >
                {label(`presets.${preset}`)}
              </button>
            ))}
          </div>
        )}
        <TextField
          label={label('userSearchBase')}
          hint={label('userSearchBaseHint')}
          path="/ldap/userSearchBase"
          technical
          value={value.userSearchBase}
          onChange={(userSearchBase) => {
            onChange({ ...value, userSearchBase });
          }}
        />
        <TextField
          label={label('userFilter')}
          hint={t('config.users.directories.ldap.userFilterHint', { placeholder: '{login}' })}
          path="/ldap/userFilter"
          technical
          value={value.userFilter}
          onChange={(userFilter) => {
            onChange({ ...value, userFilter });
          }}
        />
        <Choice
          label={label('groupMembership')}
          path="/ldap/groupMembership"
          value={value.groupMembership ?? 'memberOf'}
          options={membershipModes.map((mode) => ({ value: mode, label: label(`memberships.${mode}`) }))}
          onChange={(groupMembership) => {
            onChange({ ...value, groupMembership });
          }}
        />
        {(value.groupMembership ?? 'memberOf') === 'memberOf' ? null : (
          <TextField
            label={label('groupSearchBase')}
            path="/ldap/groupSearchBase"
            technical
            value={value.groupSearchBase ?? ''}
            onChange={(text) => {
              onChange({ ...value, groupSearchBase: orNull(text) });
            }}
          />
        )}
        {value.groupMembership === 'groupSearch' ? (
          <TextField
            label={label('groupFilter')}
            hint={t('config.users.directories.ldap.groupFilterHint', { placeholder: '{dn}' })}
            path="/ldap/groupFilter"
            technical
            value={value.groupFilter ?? ''}
            onChange={(text) => {
              onChange({ ...value, groupFilter: orNull(text) });
            }}
          />
        ) : null}
        <details>
          <summary className="cursor-pointer text-sm">{label('attributes')}</summary>
          <div className="mt-2 grid grid-cols-2 gap-3">
            {(['displayName', 'email', 'phone', 'language', 'uniqueId'] as const).map((attribute) => (
              <TextField
                key={attribute}
                label={attribute === 'uniqueId' ? label('uniqueId') : t(`config.users.identity.${attribute}`)}
                path={`/ldap/attributes/${attribute}`}
                technical
                value={attributes[attribute] ?? ''}
                onChange={(text) => {
                  onChange({
                    ...value,
                    attributes: { ...attributes, [attribute]: attribute === 'uniqueId' ? orNull(text) : text },
                  });
                }}
              />
            ))}
          </div>
        </details>
      </Part>
    </>
  );
}

const words = (text: string) => text.split(/[\s,]+/).filter((word) => word !== '');

function OidcFields(props: { value: OidcSettings; secret: ReactNode; onChange(value: OidcSettings): void }) {
  const t = useT('app');
  const { value, onChange } = props;
  const label = (key: string) => t(`config.users.directories.oidc.${key}`);
  const claims = value.claims ?? defaultClaims;
  // What is typed, until the form has another provider: a list is not cut into words under the cursor.
  const [scopes, setScopes] = useState((value.scopes ?? []).join(' '));
  const [logins, setLogins] = useState(claims.login.join(' '));
  return (
    <>
      <Part title={label('connection')}>
        <TextField
          label={label('issuer')}
          hint={label('issuerHint')}
          path="/oidc/issuer"
          technical
          value={value.issuer}
          onChange={(issuer) => {
            onChange({ ...value, issuer });
          }}
        />
        <TextField
          label={label('clientId')}
          path="/oidc/clientId"
          technical
          value={value.clientId}
          onChange={(clientId) => {
            onChange({ ...value, clientId });
          }}
        />
        <Check
          label={label('confidentialClient')}
          checked={value.confidentialClient}
          onChange={(confidentialClient) => {
            onChange({ ...value, confidentialClient });
          }}
        />
        {value.confidentialClient ? props.secret : null}
        <TextField
          label={label('callbackUrl')}
          hint={t('config.users.directories.oidc.callbackUrlHint', { path: '/api/v1/auth/oidc/callback' })}
          path="/oidc/callbackUrl"
          technical
          value={value.callbackUrl ?? ''}
          onChange={(text) => {
            onChange({ ...value, callbackUrl: orNull(text) });
          }}
        />
      </Part>
      <Part title={label('people')}>
        <TextField
          label={label('groups')}
          hint={label('groupsHint')}
          path="/oidc/claims/groups"
          technical
          value={claims.groups ?? ''}
          onChange={(text) => {
            onChange({ ...value, claims: { ...claims, groups: orNull(text) } });
          }}
        />
        <details>
          <summary className="cursor-pointer text-sm">{label('claims')}</summary>
          <div className="mt-2 grid grid-cols-2 gap-3">
            <TextField
              label={label('scopes')}
              hint={label('scopesHint')}
              path="/oidc/scopes"
              technical
              value={scopes}
              onChange={(text) => {
                setScopes(text);
                onChange({ ...value, scopes: words(text).length === 0 ? null : words(text) });
              }}
            />
            <TextField
              label={t('config.users.identity.login')}
              hint={label('loginHint')}
              path="/oidc/claims/login"
              technical
              value={logins}
              onChange={(text) => {
                setLogins(text);
                onChange({ ...value, claims: { ...claims, login: words(text) } });
              }}
            />
            {(['displayName', 'email'] as const).map((claim) => (
              <TextField
                key={claim}
                label={t(`config.users.identity.${claim}`)}
                path={`/oidc/claims/${claim}`}
                technical
                value={claims[claim]}
                onChange={(text) => {
                  onChange({ ...value, claims: { ...claims, [claim]: text } });
                }}
              />
            ))}
          </div>
        </details>
      </Part>
    </>
  );
}

/** Which group of the directory gives which template and which user groups (IDN §8, `mappings`). */
function Mappings(props: {
  kind: ProviderFields['kind'];
  value: GroupMapping[];
  onChange(value: GroupMapping[]): void;
}) {
  const t = useT('app');
  const { readOnly, errors } = useContext(FormContext);
  const templates = (useAllUsers().data ?? []).filter(isTemplate);
  const groups = useGroupRecords().data ?? [];
  const { value, onChange } = props;
  const label = (key: string) => t(`config.users.directories.mapping.${key}`);
  const change = (index: number, next: GroupMapping) => {
    onChange(value.map((mapping, at) => (at === index ? next : mapping)));
  };
  return (
    <Part title={label('title')}>
      <p className="text-sm text-wp-text-muted">{label('explanation')}</p>
      <ul className="flex flex-col gap-3">
        {value.map((mapping, index) => (
          <li
            // A row has no id of its own, and rows are only added at the end and removed.
            key={index}
            data-testid="provider-mapping"
            className="flex flex-col gap-2 rounded border border-wp-border p-2"
          >
            <TextField
              label={label(props.kind === 'ldap' ? 'groupDn' : 'groupClaim')}
              path={`/mappings/${String(index)}/group`}
              invalid={errors.has(`/mappings/${String(index)}`)}
              technical
              value={mapping.group}
              onChange={(group) => {
                change(index, { ...mapping, group });
              }}
            />
            <Choice
              label={t('config.users.template')}
              path={`/mappings/${String(index)}/templateUserId`}
              value={mapping.templateUserId ?? ''}
              options={[
                { value: '', label: label('noTemplate') },
                ...templates.map((template) => ({ value: template.id, label: template.displayName })),
                // One that is no template any more, or that the caller may not see, stays as it is.
                ...(mapping.templateUserId === null || templates.some((user) => user.id === mapping.templateUserId)
                  ? []
                  : [{ value: mapping.templateUserId, label: mapping.templateUserId }]),
              ]}
              onChange={(id) => {
                change(index, { ...mapping, templateUserId: id === '' ? null : id });
              }}
            />
            <fieldset className="flex flex-wrap gap-x-4 gap-y-1">
              <legend className="text-sm">{t('config.sections.groups')}</legend>
              {groups.map((group) => (
                <Check
                  key={group.id}
                  label={group.name}
                  checked={mapping.userGroupIds.includes(group.id)}
                  onChange={(checked) => {
                    change(index, {
                      ...mapping,
                      userGroupIds: checked
                        ? [...mapping.userGroupIds, group.id]
                        : mapping.userGroupIds.filter((id) => id !== group.id),
                    });
                  }}
                />
              ))}
            </fieldset>
            {errors.has(`/mappings/${String(index)}`) ? (
              <p role="alert" className="text-xs text-wp-state-alarm-fg">
                {errors.get(`/mappings/${String(index)}`)}
              </p>
            ) : null}
            {readOnly ? null : (
              <button
                type="button"
                className={`${buttonClass} self-start`}
                aria-label={t('config.users.directories.mapping.removeNamed', { group: mapping.group })}
                onClick={() => {
                  onChange(value.filter((_, at) => at !== index));
                }}
              >
                {t('config.users.groups.remove')}
              </button>
            )}
          </li>
        ))}
      </ul>
      {readOnly ? null : (
        <button
          type="button"
          className={`${buttonClass} self-start`}
          onClick={() => {
            onChange([...value, { group: '', templateUserId: null, userGroupIds: [] }]);
          }}
        >
          {label('add')}
        </button>
      )}
    </Part>
  );
}

/** The body of a save or a test: without the spaces and empty lines of typing. */
function bodyOf(fields: ProviderFields, secret: string): ProviderFields & { secret?: string } {
  const { ldap, oidc } = fields;
  const needsSecret = ldap !== null || oidc?.confidentialClient === true;
  return {
    ...fields,
    name: fields.name.trim(),
    ldap: ldap === null ? null : { ...ldap, servers: ldap.servers.map((s) => s.trim()).filter((s) => s !== '') },
    mappings: fields.mappings.map((mapping) => ({ ...mapping, group: mapping.group.trim() })),
    // A client that has become public has no secret any more.
    ...(needsSecret ? (secret === '' ? {} : { secret }) : { secret: '' }),
  };
}

/**
 * `/config/directories/:id` (`new-ldap` and `new-oidc` create): a directory or a sign-on provider, its mappings and the test of
 * its settings before they are saved (UIF §10). Saved at once, not through a draft. The secret is only ever written.
 */
export function DirectoryEditor() {
  const { id = '' } = useParams();
  const api = useProvidersApi();
  const view = usePermission(configPermissions.usersView).allowed;
  const creating = id === 'new-ldap' ? 'ldap' : id === 'new-oidc' ? 'oidc' : undefined;
  const provider = useQuery({
    queryKey: providerKeys.one(id),
    queryFn: () => api.get(id),
    enabled: creating === undefined && view,
  });
  const t = useT('app');
  const [saved, setSaved] = useState<string | undefined>(undefined);
  if (creating === undefined && provider.data === undefined) {
    return (
      <ConfigPage path={pagePath} title={t('config.sections.directories')} error={provider.error ?? undefined}>
        {null}
      </ConfigPage>
    );
  }
  return (
    <ProviderForm
      key={id}
      kind={creating ?? provider.data?.kind ?? 'ldap'}
      latest={provider.data}
      created={saved === id}
      onCreated={setSaved}
    />
  );
}

/** The settings of a provider, without what the server adds to them. */
const fieldsOf = (stored: ProviderFields): ProviderFields => ({
  name: stored.name,
  kind: stored.kind,
  enabled: stored.enabled,
  order: stored.order,
  provisioning: stored.provisioning,
  mappings: stored.mappings,
  ldap: stored.ldap === null ? null : { ...newLdap(), ...stored.ldap },
  oidc: stored.oidc,
});

const same = (a: unknown, b: unknown) => JSON.stringify(a) === JSON.stringify(b);

/** `theirs` with what was changed in `mine` since `base`, field by field. */
function merge<T extends object>(base: T, mine: T, theirs: T): T {
  const changed = (Object.keys(mine) as (keyof T)[]).filter((key) => !same(mine[key], base[key]));
  return { ...theirs, ...Object.fromEntries(changed.map((key) => [key, mine[key]])) };
}

function mergeProvider(base: ProviderFields, mine: ProviderFields, theirs: ProviderFields): ProviderFields {
  return {
    ...merge(base, mine, theirs),
    ldap: base.ldap && mine.ldap && theirs.ldap ? merge(base.ldap, mine.ldap, theirs.ldap) : theirs.ldap,
    oidc: base.oidc && mine.oidc && theirs.oidc ? merge(base.oidc, mine.oidc, theirs.oidc) : theirs.oidc,
  };
}

function ProviderForm(props: {
  kind: ProviderFields['kind'];
  /** The provider as the server has it now; undefined for a new one. */
  latest: ProviderRecord | undefined;
  /** Whether it was created here a moment ago. */
  created: boolean;
  onCreated(id: string): void;
}) {
  const t = useT('app');
  const api = useProvidersApi();
  const queryClient = useQueryClient();
  const { navigate } = useTabs();
  const codeText = useCodeText();
  const editable = useMayEdit();
  const { latest } = props;
  // What the form started from. Another version of the server replaces it only while nothing was typed.
  const [base, setBase] = useState(latest);
  const stored: ProviderFields = base ?? newProvider(props.kind);
  const id = base?.id;
  const [fields, setFields] = useState<ProviderFields>(() => fieldsOf(stored));
  const [secret, setSecret] = useState('');
  const [asking, setAsking] = useState(false);
  const [touched, setTouched] = useState(false);
  // A save or a deletion is on its way: both may leave the form themselves.
  const [sending, setSending] = useState(false);
  const [saved, setSaved] = useState(props.created);
  // Counts the times the form was filled again: what a field keeps of its own typing goes with it.
  const [filled, setFilled] = useState(0);
  const fill = (record: ProviderRecord, next: ProviderFields, keep: boolean) => {
    setBase(record);
    setFields(next);
    setTouched(keep);
    setFilled(filled + 1);
    if (!keep) {
      setSecret('');
    }
  };
  const newer = latest !== undefined && base !== undefined && latest.version > base.version ? latest : undefined;
  if (newer !== undefined && !touched) {
    fill(newer, fieldsOf(newer), false);
    setSaved(false);
  }
  const form = useRef<HTMLDivElement>(null);
  const body = bodyOf(fields, secret);
  const save = useMutation({
    mutationFn: () => (id === undefined ? api.create(body) : api.update(id, body, base?.version ?? 0)),
    onSuccess: async (record) => {
      queryClient.setQueryData(providerKeys.one(record.id), record);
      if (id === undefined) {
        props.onCreated(record.id);
        navigate(`${pagePath}/${record.id}`, { replace: true });
      } else {
        fill(record, fieldsOf(record), false);
        setSaved(true);
      }
      await queryClient.invalidateQueries({ queryKey: providerKeys.list });
    },
    onError: async (error) => {
      // Somebody else saved first: reading it again brings the question.
      if (error instanceof ApiError && error.status === 412 && id !== undefined) {
        await queryClient.invalidateQueries({ queryKey: providerKeys.one(id) });
      }
    },
    onSettled: () => {
      setSending(false);
    },
  });
  const remove = useMutation({
    mutationFn: () => api.remove(id ?? ''),
    onSuccess: async () => {
      await queryClient.invalidateQueries({ queryKey: providerKeys.list });
      navigate(pagePath);
    },
    onSettled: () => {
      setSending(false);
    },
  });
  const leaveQuestion = useLeaveGuard(touched && !sending);
  const change = (next: Partial<ProviderFields>) => {
    setFields((before) => ({ ...before, ...next }));
    setTouched(true);
    save.reset();
  };
  // The field that was refused may be far down the form.
  useEffect(() => {
    if (save.error !== null) {
      form.current?.querySelector<HTMLElement>('[aria-invalid="true"]')?.focus();
    }
  }, [save.error]);
  const errors = new Map(
    save.error instanceof ApiError
      ? save.error.fieldErrors.map((error) => [error.path, codeText(error.code, error.args)] as const)
      : [],
  );
  const secretField = (
    <TextField
      label={t(`config.users.directories.secrets.${fields.kind}`)}
      {...(base?.hasSecret === true ? { hint: t('config.users.directories.secrets.stored') } : {})}
      path="/secret"
      type="password"
      technical
      value={secret}
      onChange={(text) => {
        setSecret(text);
        setTouched(true);
        save.reset();
      }}
    />
  );
  return (
    <ConfigPage
      path={pagePath}
      title={
        stored.name === ''
          ? t(`config.users.directories.${fields.kind === 'ldap' ? 'newLdap' : 'newOidc'}`)
          : stored.name
      }
      toolbar={
        editable ? (
          <>
            {id === undefined ? null : (
              <button
                type="button"
                className={buttonClass}
                onClick={() => {
                  setAsking(true);
                }}
              >
                {t('config.users.groups.delete')}
              </button>
            )}
            <button
              type="button"
              className={primaryButtonClass}
              disabled={body.name === '' || save.isPending || newer !== undefined}
              onClick={() => {
                setSending(true);
                save.mutate();
              }}
            >
              {t('config.users.save')}
            </button>
          </>
        ) : null
      }
    >
      <FormContext.Provider value={{ readOnly: !editable, errors }}>
        <div className="flex max-w-3xl flex-col gap-4" data-testid="directory-editor" ref={form}>
          {editable ? null : <p className="text-sm text-wp-text-muted">{t('config.users.adminOnly')}</p>}
          {newer !== undefined && touched ? (
            <div role="alert" data-testid="conflict-prompt" className="flex flex-wrap items-center gap-2 text-sm">
              <span>{t('config.editor.conflict')}</span>
              <button
                type="button"
                className={buttonClass}
                onClick={() => {
                  save.reset();
                  fill(newer, mergeProvider(fieldsOf(stored), fields, fieldsOf(newer)), true);
                }}
              >
                {t('config.editor.merge')}
              </button>
              <button
                type="button"
                className={buttonClass}
                onClick={() => {
                  save.reset();
                  fill(newer, fieldsOf(newer), false);
                }}
              >
                {t('config.editor.reload')}
              </button>
            </div>
          ) : null}
          {saved && !touched ? (
            <p role="status" className="text-sm">
              {t('config.users.directories.saved')}
            </p>
          ) : null}
          {save.error === null || newer !== undefined ? null : <PageError error={save.error} />}
          {remove.error === null ? null : <PageError error={remove.error} />}
          <Part title={t('config.users.directories.general')}>
            <TextField
              label={t('config.users.directories.name')}
              path="/name"
              value={fields.name}
              onChange={(name) => {
                change({ name });
              }}
            />
            <Check
              label={t('config.users.directories.enabledHint')}
              checked={fields.enabled}
              onChange={(enabled) => {
                change({ enabled });
              }}
            />
            <Check
              label={t('config.users.directories.jit')}
              checked={fields.provisioning === 'jit'}
              onChange={(jit) => {
                change({ provisioning: jit ? 'jit' : 'existingOnly' });
              }}
            />
            {fields.kind === 'ldap' ? (
              <TextField
                label={t('config.users.directories.order')}
                hint={t('config.users.directories.orderHint')}
                path="/order"
                type="number"
                value={String(fields.order)}
                onChange={(text) => {
                  change({ order: Number(text) });
                }}
              />
            ) : null}
          </Part>
          {fields.ldap === null ? null : (
            <LdapFields
              value={fields.ldap}
              secret={secretField}
              onChange={(ldap) => {
                change({ ldap });
              }}
            />
          )}
          {fields.oidc === null ? null : (
            <OidcFields
              key={filled}
              value={fields.oidc}
              secret={secretField}
              onChange={(oidc) => {
                change({ oidc });
              }}
            />
          )}
          <Mappings
            kind={fields.kind}
            value={fields.mappings}
            onChange={(mappings) => {
              change({ mappings });
            }}
          />
          {editable ? <ProviderTest key={JSON.stringify(body)} id={id} provider={body} /> : null}
        </div>
      </FormContext.Provider>
      {leaveQuestion}
      <ConfirmDialog
        open={asking}
        onOpenChange={setAsking}
        onConfirm={() => {
          setSending(true);
          remove.mutate();
        }}
        title={t('config.users.directories.deleteTitle')}
        description={t('config.users.directories.deleteText', { name: stored.name })}
        confirmLabel={t('config.users.groups.delete')}
        isDestructive
      />
    </ConfigPage>
  );
}
