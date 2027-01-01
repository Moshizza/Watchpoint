import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { formatDateTime, useCulture, useT } from '@watchpoint/i18n';
import { TabLink } from '@watchpoint/operation';
import {
  Button,
  Card,
  Checkbox,
  ConfirmDialog,
  DateTimeInput,
  Field,
  ListBox,
  PasswordInput,
  Select,
  TextInput,
} from '@watchpoint/ui';
import { useState } from 'react';
import { useUserTimeZone } from '../drafts/PublishDialog.tsx';
import { PageError } from '../shared/ConfigPage.tsx';
import { configPermissions } from '../shared/routes.ts';
import { usePermission } from '../shared/usePermission.ts';
import { useSystemApi } from '../system/systemApi.ts';
import { clientKinds } from './GrantDialog.tsx';
import { usersKeys } from './queries.ts';
import {
  isExternal,
  isProtectedAccount,
  useIsAdministrator,
  useUsersApi,
  type SessionPolicy,
  type UserPatch,
  type UserRecord,
} from './usersApi.ts';
import { usersEdit } from './GroupsEditor.tsx';

export const languages = ['en', 'fr', 'ar'] as const;
export const mfaPolicies = ['inherit', 'required', 'notRequired'] as const;
const defaultPolicy: SessionPolicy = { maxConcurrentSessions: 0, idleLockMinutes: 15, maxSessionLengthMinutes: 10_080 };

/** The fields of `edits` that differ from `user` (the `PATCH` body). */
export function patchOf(user: UserRecord, edits: UserPatch): UserPatch {
  const patch: Record<string, unknown> = {};
  for (const [key, value] of Object.entries(edits)) {
    if (JSON.stringify(value) !== JSON.stringify((user as unknown as Record<string, unknown>)[key])) {
      patch[key] = value;
    }
  }
  return patch as UserPatch;
}

/** Saves a user's edits with `If-Match`, then refreshes the user and the lists. */
function useUserSave(user: UserRecord, onSaved: () => void) {
  const api = useUsersApi();
  const queryClient = useQueryClient();
  return useMutation({
    mutationFn: (patch: UserPatch) => api.updateUser(user, patch),
    onSuccess: (saved) => {
      queryClient.setQueryData(usersKeys.user(user.id), saved);
      void queryClient.invalidateQueries({ queryKey: usersKeys.users });
      onSaved();
    },
  });
}

/**
 * What the signed-in user may do on `user`: `config.users.edit`, and for an administrator or break-glass target also
 * being an administrator (U8, IDN §3). MFA reset and unlock need an administrator on any target (IDN §10, §5).
 */
export function useAccountGate(user: Pick<UserRecord, 'administrator' | 'kind'>): {
  edit: boolean;
  administrator: boolean;
  adminOnly: boolean;
} {
  const edit = usePermission(usersEdit).allowed;
  const administrator = useIsAdministrator();
  const adminOnly = edit && !administrator && isProtectedAccount(user);
  return { edit: edit && !adminOnly, administrator, adminOnly };
}

/** The note shown instead of the actions on an administrator or break-glass account to a non-administrator. */
function AdminOnlyNote() {
  const t = useT('app');
  return (
    <p role="note" className="text-wp-text-muted" data-testid="admin-only">
      {t('config.users.adminOnly')}
    </p>
  );
}

/** An optional instant: a checkbox, then the date and time (the user's time zone). */
function OptionalInstant(props: {
  label: string;
  value: string | null | undefined;
  disabled: boolean;
  fallback: () => Date;
  onChange(value: string | null): void;
}) {
  const timeZone = useUserTimeZone();
  const set = props.value !== null && props.value !== undefined;
  return (
    <fieldset className="flex flex-col gap-1" disabled={props.disabled}>
      <legend>
        <Checkbox
          checked={set}
          onChange={(event) => {
            props.onChange(event.target.checked ? props.fallback().toISOString() : null);
          }}
        >
          {props.label}
        </Checkbox>
      </legend>
      {set ? (
        <DateTimeInput
          label={props.label}
          value={props.value ?? ''}
          timeZone={timeZone}
          onChange={(value) => {
            props.onChange(value.toISOString());
          }}
        />
      ) : null}
    </fieldset>
  );
}

/**
 * Identity tab (UIF §10): name, login, e-mail, phone, language, time zone, validity, enabled; the directory source is
 * read-only, and so are the identity fields of directory and OIDC users.
 */
export function IdentityTab(props: { user: UserRecord }) {
  const t = useT('app');
  const { user } = props;
  const gate = useAccountGate(user);
  const edit = gate.edit;
  const [edits, setEdits] = useState<UserPatch | undefined>(undefined);
  const save = useUserSave(user, () => {
    setEdits(undefined);
  });
  const external = isExternal(user);
  const value: UserPatch = {
    displayName: user.displayName,
    email: user.email,
    phone: user.phone ?? null,
    language: user.language,
    timeZone: user.timeZone ?? null,
    enabled: user.enabled,
    validFrom: user.validFrom ?? null,
    validUntil: user.validUntil ?? null,
    ...edits,
  };
  const set = (patch: UserPatch) => {
    setEdits((current) => ({ ...current, ...patch }));
  };
  const patch = patchOf(user, edits ?? {});
  const directoryLocked = !edit || external;
  const hint = external ? t('config.users.identity.fromDirectory') : undefined;
  return (
    <form
      className="max-w-xl text-sm"
      data-testid="identity-tab"
      onSubmit={(event) => {
        event.preventDefault();
        save.mutate(patch);
      }}
    >
      <Card>
        {' '}
        <p data-testid="auth-source">
          {t('config.users.identity.source', {
            source: t(`config.users.authSource.${user.authSource ?? 'local'}`),
            provider: user.externalProvider ?? '',
          })}
        </p>
        <Field label={t('config.users.identity.displayName')} hint={hint}>
          <TextInput
            size="sm"
            readOnly={directoryLocked}
            value={value.displayName ?? ''}
            onChange={(event) => {
              set({ displayName: event.target.value });
            }}
          />
        </Field>
        <Field label={t('config.users.identity.login')}>
          <TextInput size="sm" readOnly value={user.login} dir="ltr" />
        </Field>
        <Field label={t('config.users.identity.email')} hint={hint}>
          <TextInput
            type="email"
            size="sm"
            readOnly={directoryLocked}
            value={value.email ?? ''}
            dir="ltr"
            onChange={(event) => {
              set({ email: event.target.value === '' ? null : event.target.value });
            }}
          />
        </Field>
        <Field label={t('config.users.identity.phone')} hint={hint}>
          <TextInput
            type="tel"
            size="sm"
            readOnly={directoryLocked}
            value={value.phone ?? ''}
            dir="ltr"
            onChange={(event) => {
              set({ phone: event.target.value === '' ? null : event.target.value });
            }}
          />
        </Field>
        <Field label={t('config.users.identity.language')}>
          <Select
            size="sm"
            disabled={!edit}
            value={value.language}
            onChange={(event) => {
              set({ language: event.target.value });
            }}
          >
            {languages.map((language) => (
              <option key={language} value={language}>
                {t(`config.users.languages.${language}`)}
              </option>
            ))}
          </Select>
        </Field>
        <Field label={t('config.users.identity.timeZone')} hint={t('config.users.identity.timeZoneHint')}>
          <TextInput
            size="sm"
            readOnly={!edit}
            value={value.timeZone ?? ''}
            dir="ltr"
            onChange={(event) => {
              set({ timeZone: event.target.value === '' ? null : event.target.value });
            }}
          />
        </Field>
        <OptionalInstant
          label={t('config.users.identity.validFrom')}
          value={value.validFrom}
          disabled={!edit}
          fallback={() => new Date()}
          onChange={(validFrom) => {
            set({ validFrom });
          }}
        />
        <OptionalInstant
          label={t('config.users.identity.validUntil')}
          value={value.validUntil}
          disabled={!edit}
          fallback={() => new Date(Date.now() + 365 * 24 * 3_600_000)}
          onChange={(validUntil) => {
            set({ validUntil });
          }}
        />
        <Checkbox
          disabled={!edit}
          checked={value.enabled ?? true}
          onChange={(event) => {
            set({ enabled: event.target.checked });
          }}
        >
          {t('config.users.identity.enabled')}
        </Checkbox>
        {gate.adminOnly ? <AdminOnlyNote /> : null}
        {save.error === null ? null : <PageError error={save.error} />}
        {edit ? (
          <div className="flex gap-2">
            <Button type="submit" variant="primary" disabled={Object.keys(patch).length === 0 || save.isPending}>
              {t('config.users.save')}
            </Button>
            <Button
              disabled={edits === undefined}
              onClick={() => {
                setEdits(undefined);
              }}
            >
              {t('config.users.discard')}
            </Button>
          </div>
        ) : null}
      </Card>{' '}
    </form>
  );
}

/** Password reset by an administrator (local accounts): `POST /users/{id}/password`. */
function PasswordReset(props: { user: UserRecord; edit: boolean }) {
  const t = useT('app');
  const api = useUsersApi();
  const [password, setPassword] = useState('');
  const [mustChange, setMustChange] = useState(true);
  const reset = useMutation({
    mutationFn: () => api.resetPassword(props.user.id, { password, mustChange }),
    onSuccess: () => {
      setPassword('');
    },
  });
  if (props.user.authSource !== undefined && props.user.authSource !== 'local') {
    return <p className="text-wp-text-muted">{t('config.users.security.noLocalPassword')}</p>;
  }
  return (
    <div className="flex flex-col gap-2" data-testid="password-reset">
      <Field label={t('config.users.security.newPassword')}>
        <PasswordInput
          autoComplete="new-password"
          size="sm"
          disabled={!props.edit}
          value={password}
          onChange={(event) => {
            setPassword(event.target.value);
          }}
        />
      </Field>
      <Checkbox
        disabled={!props.edit}
        checked={mustChange}
        onChange={(event) => {
          setMustChange(event.target.checked);
        }}
      >
        {t('config.users.security.mustChange')}
      </Checkbox>
      {props.edit ? (
        <Button
          size="sm"
          className="self-start"
          disabled={password === '' || reset.isPending}
          onClick={() => {
            reset.mutate();
          }}
        >
          {t('config.users.security.resetPassword')}
        </Button>
      ) : null}
      {reset.isSuccess ? (
        <p role="status" data-testid="password-reset-done">
          {t('config.users.security.passwordReset')}
        </p>
      ) : null}
      {reset.error === null ? null : <PageError error={reset.error} />}
    </div>
  );
}

/** Lockout state and unlock (`GET /users/{id}/lockout`, `POST …/unlock`). */
function Lockout(props: { user: UserRecord; edit: boolean }) {
  const t = useT('app');
  const api = useUsersApi();
  const queryClient = useQueryClient();
  const { culture } = useCulture();
  const timeZone = useUserTimeZone();
  const key = [...usersKeys.user(props.user.id), 'lockout'];
  const lockout = useQuery({ queryKey: key, queryFn: () => api.lockout(props.user.id) });
  const unlock = useMutation({
    mutationFn: () => api.unlock(props.user.id),
    onSuccess: () => void queryClient.invalidateQueries({ queryKey: key }),
  });
  const [now] = useState(() => Date.now());
  const until = lockout.data?.lockedUntil ?? null;
  const locked = until !== null && new Date(until).getTime() > now;
  return (
    <div className="flex items-center gap-2" data-testid="lockout">
      <span>
        {locked
          ? t('config.users.security.lockedUntil', {
              at: formatDateTime(until, { culture, timeZone, style: 'short' }),
            })
          : t('config.users.security.notLocked', { count: lockout.data?.recentFailures ?? 0 })}
      </span>
      {locked && props.edit ? (
        <Button
          size="sm"
          onClick={() => {
            unlock.mutate();
          }}
        >
          {t('config.users.security.unlock')}
        </Button>
      ) : null}
      {unlock.error === null ? null : <PageError error={unlock.error} />}
    </div>
  );
}

/**
 * Security tab (UIF §10, not for templates): password reset, lockout, MFA status and reset, client access kinds,
 * workstation restrictions and session policy.
 */
export function SecurityTab(props: { user: UserRecord }) {
  const t = useT('app');
  const { user } = props;
  const api = useUsersApi();
  const system = useSystemApi();
  const gate = useAccountGate(user);
  const edit = gate.edit;
  const workstationsView = usePermission(configPermissions.workstationsView).allowed;
  const workstations = useQuery({
    queryKey: ['system', 'workstations'],
    queryFn: () => system.workstations(),
    enabled: workstationsView,
  });
  const [edits, setEdits] = useState<UserPatch | undefined>(undefined);
  const [resettingMfa, setResettingMfa] = useState(false);
  const save = useUserSave(user, () => {
    setEdits(undefined);
  });
  const resetMfa = useMutation({
    mutationFn: () => api.resetMfa(user.id),
    onSuccess: () => {
      setResettingMfa(false);
    },
  });
  const value = {
    allowedClients: user.allowedClients ?? [],
    allowedWorkstations: user.allowedWorkstations ?? [],
    sessionPolicy: user.sessionPolicy ?? defaultPolicy,
    mfa: user.mfa ?? 'inherit',
    ...edits,
  };
  const set = (patch: UserPatch) => {
    setEdits((current) => ({ ...current, ...patch }));
  };
  const patch = patchOf(user, edits ?? {});
  const policy = (key: keyof SessionPolicy, raw: string) => {
    const parsed = Number.parseInt(raw, 10);
    set({ sessionPolicy: { ...value.sessionPolicy, [key]: Number.isFinite(parsed) ? parsed : 0 } });
  };
  const neverLocks = value.sessionPolicy.idleLockMinutes === 0;
  const setIdleLock = (idleLockMinutes: number) => {
    set({ sessionPolicy: { ...value.sessionPolicy, idleLockMinutes } });
  };
  const toggleClient = (kind: string, on: boolean) => {
    const rest = value.allowedClients.filter((item) => item !== kind);
    set({ allowedClients: on ? [...rest, kind] : rest });
  };
  return (
    <div className="flex max-w-xl flex-col gap-4 text-sm" data-testid="security-tab">
      <Card title={t('config.users.security.password')}>
        {gate.adminOnly ? <AdminOnlyNote /> : null}
        {gate.administrator ? (
          <PasswordReset user={user} edit={edit} />
        ) : (
          <p className="text-wp-text-muted" data-testid="password-admin-only">
            {t('config.users.security.passwordAdminOnly')}
          </p>
        )}
        <Lockout user={user} edit={edit && gate.administrator} />
      </Card>
      <div data-testid="mfa">
        <Card title={t('config.users.security.mfa')}>
          <p data-testid="mfa-status">
            {t(
              user.mfaEnrolled === true ? 'config.users.security.mfaEnrolled' : 'config.users.security.mfaNotEnrolled',
            )}
          </p>
          <Field label={t('config.users.security.mfaPolicy')}>
            <Select
              size="sm"
              disabled={!edit}
              value={value.mfa}
              onChange={(event) => {
                set({ mfa: event.target.value });
              }}
            >
              {mfaPolicies.map((policyName) => (
                <option key={policyName} value={policyName}>
                  {t(`config.users.mfa.${policyName}`)}
                </option>
              ))}
            </Select>
          </Field>
          {edit && gate.administrator ? (
            <Button
              size="sm"
              className="self-start"
              onClick={() => {
                setResettingMfa(true);
              }}
            >
              {t('config.users.security.resetMfa')}
            </Button>
          ) : null}
          {resetMfa.isSuccess ? (
            <p role="status" data-testid="mfa-reset-done">
              {t('config.users.security.mfaReset')}
            </p>
          ) : null}
          {resetMfa.error === null ? null : <PageError error={resetMfa.error} />}
        </Card>
      </div>
      <Card>
        {' '}
        <fieldset className="flex flex-col gap-1" disabled={!edit} data-testid="client-kinds">
          <legend className="font-semibold">{t('config.users.security.clients')}</legend>
          <span className="text-wp-text-muted">{t('config.users.security.clientsHint')}</span>
          {clientKinds.map((kind) => (
            <Checkbox
              key={kind}
              checked={value.allowedClients.includes(kind)}
              onChange={(event) => {
                toggleClient(kind, event.target.checked);
              }}
            >
              {t(`config.users.clientKinds.${kind}`)}
            </Checkbox>
          ))}
        </fieldset>
        <Field label={t('config.users.security.workstations')} hint={t('config.users.security.workstationsHint')}>
          {workstations.data === undefined ? (
            <TextInput
              size="sm"
              readOnly={!edit}
              value={value.allowedWorkstations.join(', ')}
              onChange={(event) => {
                set({
                  allowedWorkstations: event.target.value
                    .split(',')
                    .map((item) => item.trim())
                    .filter((item) => item !== ''),
                });
              }}
            />
          ) : (
            <ListBox
              rows={5}
              disabled={!edit}
              value={value.allowedWorkstations}
              onChange={(event) => {
                set({ allowedWorkstations: Array.from(event.target.selectedOptions, (option) => option.value) });
              }}
            >
              {workstations.data
                .filter((workstation) => workstation.revokedAt === null)
                .map((workstation) => (
                  <option key={workstation.id} value={workstation.id}>
                    {workstation.name}
                  </option>
                ))}
            </ListBox>
          )}
        </Field>
      </Card>
      <Card>
        {' '}
        <fieldset className="flex flex-col gap-2" disabled={!edit} data-testid="session-policy">
          <legend className="font-semibold">{t('config.users.security.sessionPolicy')}</legend>
          <Field label={t('config.users.security.maxSessions')} hint={t('config.users.security.maxSessionsHint')}>
            <TextInput
              type="number"
              min={0}
              size="sm"
              value={value.sessionPolicy.maxConcurrentSessions}
              onChange={(event) => {
                policy('maxConcurrentSessions', event.target.value);
              }}
            />
          </Field>
          <Field label={t('config.users.security.idleLock')}>
            <TextInput
              type="number"
              min={1}
              size="sm"
              disabled={neverLocks}
              value={
                neverLocks || Number.isNaN(value.sessionPolicy.idleLockMinutes)
                  ? ''
                  : value.sessionPolicy.idleLockMinutes
              }
              onChange={(event) => {
                // An empty field is no number and is refused: "never" is said with the box below only.
                setIdleLock(Number.parseInt(event.target.value, 10) || Number.NaN);
              }}
            />
          </Field>
          <Checkbox
            checked={neverLocks}
            hint={t('config.users.security.idleLockNeverHint')}
            onChange={(event) => {
              setIdleLock(event.target.checked ? 0 : defaultPolicy.idleLockMinutes);
            }}
          >
            {t('config.users.security.idleLockNever')}
          </Checkbox>
          <Field label={t('config.users.security.maxLength')}>
            <TextInput
              type="number"
              min={1}
              size="sm"
              value={value.sessionPolicy.maxSessionLengthMinutes}
              onChange={(event) => {
                policy('maxSessionLengthMinutes', event.target.value);
              }}
            />
          </Field>
        </fieldset>
      </Card>{' '}
      {save.error === null ? null : <PageError error={save.error} />}
      {edit ? (
        <div className="flex gap-2">
          <Button
            variant="primary"
            disabled={Object.keys(patch).length === 0 || save.isPending}
            onClick={() => {
              save.mutate(patch);
            }}
          >
            {t('config.users.save')}
          </Button>
          <Button
            disabled={edits === undefined}
            onClick={() => {
              setEdits(undefined);
            }}
          >
            {t('config.users.discard')}
          </Button>
        </div>
      ) : null}
      <ConfirmDialog
        open={resettingMfa}
        onOpenChange={(open) => {
          if (!open) {
            setResettingMfa(false);
          }
        }}
        onConfirm={() => {
          resetMfa.mutate();
        }}
        title={t('config.users.security.resetMfaTitle', { name: user.displayName })}
        description={t('config.users.security.resetMfaText')}
        confirmLabel={t('config.users.security.resetMfa')}
        isDestructive
        confirmDisabled={resetMfa.isPending}
      />
    </div>
  );
}

/** Audit tab (UIF §10): the user's latest entries as actor (last 30 days) and a link to the audit viewer. */
export function AuditTab(props: { user: UserRecord }) {
  const t = useT('app');
  const system = useSystemApi();
  const { culture } = useCulture();
  const timeZone = useUserTimeZone();
  const view = usePermission(configPermissions.auditView).allowed;
  const [range] = useState(() => {
    const now = Date.now();
    return { from: new Date(now - 30 * 24 * 3_600_000).toISOString(), to: new Date(now).toISOString() };
  });
  const entries = useQuery({
    queryKey: ['system', 'audit', 'user', props.user.id, range],
    queryFn: () => system.audit({ ...range, actor: [props.user.id] }, undefined, 20),
    enabled: view,
  });
  if (!view) {
    return <p className="text-sm text-wp-text-muted">{t('config.users.audit.noPermission')}</p>;
  }
  const items = entries.data?.items ?? [];
  return (
    <div className="flex flex-col gap-2 text-sm" data-testid="audit-tab">
      {entries.error === null ? null : <PageError error={entries.error} />}
      {entries.data !== undefined && items.length === 0 ? (
        <p className="text-wp-text-muted">{t('config.users.audit.none')}</p>
      ) : (
        <ul className="flex flex-col gap-1">
          {items.map((entry) => (
            <li key={entry.id}>
              {formatDateTime(entry.occurredAt, { culture, timeZone, style: 'short' })} —{' '}
              {entry.actionLabel ?? entry.action}
            </li>
          ))}
        </ul>
      )}
      <TabLink to={`/config/audit?actor=${encodeURIComponent(props.user.id)}`}>{t('config.users.audit.open')}</TabLink>
    </div>
  );
}
