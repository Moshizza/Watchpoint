import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { formatDateTime, useCulture, useT } from '@watchpoint/i18n';
import { ConfirmDialog } from '@watchpoint/ui';
import { useState } from 'react';
import { useUserTimeZone } from '../drafts/PublishDialog.tsx';
import { ConfigPage, PageError } from '../shared/ConfigPage.tsx';
import { buttonClass, Dialog, primaryButtonClass } from '../shared/Dialog.tsx';
import { configPermissions } from '../shared/routes.ts';
import { usePermission } from '../shared/usePermission.ts';
import { useSystemApi, workstationState, type EnrolmentCode, type WorkstationRecord } from './systemApi.ts';

const workstationsKey = ['system', 'workstations'] as const;
const fieldClass = 'rounded border border-wp-border bg-wp-surface px-2 py-1 text-sm';

/** Validity of a new enrolment code by default (IDN §12.1). */
export const defaultCodeMinutes = 60;

/** New enrolment code: optional name and validity, then the code and its expiry shown once with a copy button. */
function EnrolmentCodeDialog(props: { onClose(): void }) {
  const t = useT('app');
  const system = useSystemApi();
  const queryClient = useQueryClient();
  const { culture } = useCulture();
  const timeZone = useUserTimeZone();
  const [name, setName] = useState('');
  const [minutes, setMinutes] = useState(String(defaultCodeMinutes));
  const [copied, setCopied] = useState(false);
  const create = useMutation({
    mutationFn: () => {
      const valid = Number.parseInt(minutes, 10);
      return system.createEnrolmentCode({
        ...(name.trim() === '' ? {} : { name: name.trim() }),
        ...(Number.isFinite(valid) ? { validMinutes: valid } : {}),
      });
    },
    onSuccess: () => void queryClient.invalidateQueries({ queryKey: workstationsKey }),
  });
  const code: EnrolmentCode | undefined = create.data;
  const copy = async () => {
    if (code !== undefined) {
      await navigator.clipboard.writeText(code.code);
      setCopied(true);
    }
  };
  const validMinutes = Number.parseInt(minutes, 10);
  const invalid = !Number.isFinite(validMinutes) || validMinutes < 1;
  return (
    <Dialog
      title={t('config.workstations.newCode')}
      onClose={props.onClose}
      testId="enrolment-code"
      footer={
        code === undefined ? (
          <>
            <button type="button" className={buttonClass} onClick={props.onClose}>
              {t('dialog.cancel')}
            </button>
            <button
              type="button"
              className={primaryButtonClass}
              disabled={invalid || create.isPending}
              onClick={() => {
                create.mutate();
              }}
            >
              {t('config.workstations.create')}
            </button>
          </>
        ) : (
          <button type="button" className={primaryButtonClass} onClick={props.onClose}>
            {t('dialog.close')}
          </button>
        )
      }
    >
      {code === undefined ? (
        <>
          <label className="flex flex-col gap-1 text-sm">
            {t('config.workstations.codeName')}
            <input
              className={fieldClass}
              value={name}
              onChange={(event) => {
                setName(event.target.value);
              }}
            />
          </label>
          <label className="flex flex-col gap-1 text-sm">
            {t('config.workstations.codeValidity')}
            <input
              className={fieldClass}
              type="number"
              min={1}
              value={minutes}
              aria-invalid={invalid}
              onChange={(event) => {
                setMinutes(event.target.value);
              }}
            />
          </label>
          {create.error === null ? null : <PageError error={create.error} />}
        </>
      ) : (
        <div className="flex flex-col gap-2" data-testid="enrolment-code-shown">
          <p className="text-sm">{t('config.workstations.codeOnce')}</p>
          <div className="flex items-center gap-2">
            <output className="font-mono text-xl tracking-wider" data-testid="enrolment-code-value" dir="ltr">
              {code.code}
            </output>
            <button type="button" className={buttonClass} onClick={() => void copy()}>
              {copied ? t('config.workstations.copied') : t('config.workstations.copy')}
            </button>
          </div>
          <p className="text-sm" data-testid="enrolment-code-expiry">
            {t('config.workstations.codeExpires', {
              at: formatDateTime(code.expiresAt, { culture, timeZone, style: 'short' }),
            })}
          </p>
        </div>
      )}
    </Dialog>
  );
}

/** Enrolled desktop workstations (UIF §11, `admin.workstations.view`): states, new enrolment code, revoke. */
export function WorkstationsPage() {
  const t = useT('app');
  const system = useSystemApi();
  const queryClient = useQueryClient();
  const { culture } = useCulture();
  const timeZone = useUserTimeZone();
  const manage = usePermission(configPermissions.workstationsManage).allowed;
  const view = usePermission(configPermissions.workstationsView).allowed;
  const list = useQuery({ queryKey: workstationsKey, queryFn: () => system.workstations(), enabled: view });
  const [creating, setCreating] = useState(false);
  const [revoking, setRevoking] = useState<WorkstationRecord | undefined>(undefined);
  const revoke = useMutation({
    mutationFn: (id: string) => system.revokeWorkstation(id),
    onSuccess: () => {
      setRevoking(undefined);
      void queryClient.invalidateQueries({ queryKey: workstationsKey });
    },
  });
  const when = (value: string | null) =>
    value === null ? '' : formatDateTime(value, { culture, timeZone, style: 'short' });
  const now = new Date();
  return (
    <ConfigPage
      path="/config/workstations"
      title={t('config.sections.workstations')}
      error={list.error ?? undefined}
      toolbar={
        manage ? (
          <button
            type="button"
            className={primaryButtonClass}
            onClick={() => {
              setCreating(true);
            }}
          >
            {t('config.workstations.newCode')}
          </button>
        ) : null
      }
    >
      {revoke.error === null ? null : <PageError error={revoke.error} />}
      {list.data !== undefined && list.data.length === 0 ? (
        <p className="text-wp-text-muted">{t('config.workstations.none')}</p>
      ) : (
        <table className="w-full text-sm" data-testid="workstations">
          <thead>
            <tr className="text-start">
              <th scope="col">{t('config.workstations.name')}</th>
              <th scope="col">{t('config.workstations.os')}</th>
              <th scope="col">{t('config.workstations.shell')}</th>
              <th scope="col">{t('config.workstations.enrolled')}</th>
              <th scope="col">{t('config.workstations.lastSeen')}</th>
              <th scope="col">{t('config.workstations.certificate')}</th>
              <th scope="col">{t('config.workstations.state')}</th>
              {manage ? <th scope="col">{t('config.workstations.actions')}</th> : null}
            </tr>
          </thead>
          <tbody>
            {(list.data ?? []).map((workstation) => {
              const state = workstationState(workstation, now);
              return (
                <tr key={workstation.id} data-testid={`workstation-${workstation.id}`}>
                  <td>
                    <bdi>{workstation.name}</bdi>
                  </td>
                  <td>
                    <bdi>{[workstation.os, workstation.osVersion ?? ''].join(' ').trim()}</bdi>
                  </td>
                  <td>
                    <bdi>{workstation.shellVersion}</bdi>
                  </td>
                  <td>
                    {workstation.enrolledBy === null
                      ? when(workstation.enrolledAt)
                      : t('config.workstations.enrolledBy', {
                          at: when(workstation.enrolledAt),
                          by: workstation.enrolledBy,
                        })}
                  </td>
                  <td>
                    {workstation.lastSeenAt === null ? t('config.workstations.never') : when(workstation.lastSeenAt)}
                  </td>
                  <td>{when(workstation.certificateNotAfter)}</td>
                  <td>
                    <span data-state={state} data-testid={`state-${workstation.id}`}>
                      {t(`config.workstations.states.${state}`)}
                    </span>
                  </td>
                  {manage ? (
                    <td>
                      {state === 'revoked' ? null : (
                        <button
                          type="button"
                          className={buttonClass}
                          aria-label={t('config.workstations.revokeNamed', { name: workstation.name })}
                          onClick={() => {
                            setRevoking(workstation);
                          }}
                        >
                          {t('config.workstations.revoke')}
                        </button>
                      )}
                    </td>
                  ) : null}
                </tr>
              );
            })}
          </tbody>
        </table>
      )}
      {creating ? (
        <EnrolmentCodeDialog
          onClose={() => {
            setCreating(false);
          }}
        />
      ) : null}
      <ConfirmDialog
        open={revoking !== undefined}
        onOpenChange={(open) => {
          if (!open) {
            setRevoking(undefined);
          }
        }}
        onConfirm={() => {
          if (revoking !== undefined) {
            revoke.mutate(revoking.id);
          }
        }}
        title={t('config.workstations.revokeTitle', { name: revoking?.name ?? '' })}
        description={t('config.workstations.revokeText')}
        confirmLabel={t('config.workstations.revoke')}
        isDestructive
        confirmDisabled={revoke.isPending}
      />
    </ConfigPage>
  );
}
