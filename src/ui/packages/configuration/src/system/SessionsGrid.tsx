import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { formatDateTime, useCulture, useT } from '@watchpoint/i18n';
import { TabLink } from '@watchpoint/operation';
import { useId, useState } from 'react';
import { useUserTimeZone } from '../drafts/PublishDialog.tsx';
import { ConfigPage, PageError } from '../shared/ConfigPage.tsx';
import { buttonClass, Dialog, primaryButtonClass } from '../shared/Dialog.tsx';
import { configPermissions } from '../shared/routes.ts';
import { usePermission } from '../shared/usePermission.ts';
import { useUserNames } from '../users/queries.ts';
import { useUsersApi, type SessionRecord } from '../users/usersApi.ts';

export const sessionsKey = ['system', 'sessions'] as const;
/** Sessions refresh this often (UIF §11 "live updates"). */
export const sessionsRefreshMs = 15_000;
const fieldClass = 'rounded border border-wp-border bg-wp-surface px-2 py-1 text-sm';

/** Signs sessions out with a reason (`DELETE /sessions/{id}?reason=`, audited). */
function SignOutDialog(props: { sessions: readonly SessionRecord[]; onClose(done: boolean): void }) {
  const t = useT('app');
  const api = useUsersApi();
  const queryClient = useQueryClient();
  const reasonId = useId();
  const [reason, setReason] = useState('');
  const signOut = useMutation({
    mutationFn: async () => {
      for (const session of props.sessions) {
        await api.revokeSession(session.id, reason.trim());
      }
    },
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: sessionsKey });
      props.onClose(true);
    },
  });
  return (
    <Dialog
      title={t('config.sessions.signOutTitle', { count: props.sessions.length })}
      onClose={() => {
        props.onClose(false);
      }}
      testId="sign-out-dialog"
      footer={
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
            disabled={reason.trim() === '' || signOut.isPending}
            onClick={() => {
              signOut.mutate();
            }}
          >
            {t('config.sessions.signOut')}
          </button>
        </>
      }
    >
      <div className="flex flex-col gap-1 text-sm">
        <label htmlFor={reasonId}>{t('config.sessions.reason')}</label>
        <textarea
          id={reasonId}
          className={fieldClass}
          value={reason}
          onChange={(event) => {
            setReason(event.target.value);
          }}
        />
      </div>
      {signOut.error === null ? null : <PageError error={signOut.error} />}
    </Dialog>
  );
}

/**
 * Active sessions as a table (UIF §11): user, client kind, workstation, IP, started, last activity, side; single and
 * bulk sign out with a reason for `admin.sessions.manage`. `user` limits it to one user (the user editor's tab).
 */
export function SessionsTable(props: { user?: string }) {
  const t = useT('app');
  const api = useUsersApi();
  const { culture } = useCulture();
  const timeZone = useUserTimeZone();
  const userName = useUserNames();
  const manage = usePermission(configPermissions.sessionsManage).allowed;
  const sessions = useQuery({
    queryKey: [...sessionsKey, props.user ?? 'all'],
    queryFn: () => (props.user === undefined ? api.allSessions() : api.sessions(props.user)),
    refetchInterval: sessionsRefreshMs,
  });
  const [selected, setSelected] = useState<ReadonlySet<string>>(new Set());
  const [signingOut, setSigningOut] = useState<readonly SessionRecord[] | undefined>(undefined);
  const list = sessions.data ?? [];
  const when = (value: string) => formatDateTime(value, { culture, timeZone, style: 'short' });
  const chosen = list.filter((session) => selected.has(session.id));
  const workstation = (session: SessionRecord) =>
    session.workstationName == null
      ? ''
      : session.workstationVerified === true
        ? session.workstationName
        : t('config.sessions.workstationUnverified', { name: session.workstationName });
  return (
    <div className="flex flex-col gap-2">
      {sessions.error === null ? null : <PageError error={sessions.error} />}
      {manage ? (
        <div className="flex items-center gap-2 text-sm">
          <button
            type="button"
            className={buttonClass}
            disabled={chosen.length === 0}
            onClick={() => {
              setSigningOut(chosen);
            }}
          >
            {t('config.sessions.signOutSelected', { count: chosen.length })}
          </button>
        </div>
      ) : null}
      {sessions.data !== undefined && list.length === 0 ? (
        <p className="text-sm text-wp-text-muted">{t('config.sessions.none')}</p>
      ) : (
        <table className="w-full text-sm" data-testid="sessions-grid">
          <thead>
            <tr>
              {manage ? (
                <th scope="col">
                  <span className="sr-only">{t('config.sessions.select')}</span>
                </th>
              ) : null}
              {['user', 'client', 'workstation', 'ip', 'started', 'lastActivity', 'side'].map((column) => (
                <th key={column} scope="col" className="text-start">
                  {t(`config.sessions.columns.${column}`)}
                </th>
              ))}
              {manage ? (
                <th scope="col">
                  <span className="sr-only">{t('config.sessions.actions')}</span>
                </th>
              ) : null}
            </tr>
          </thead>
          <tbody>
            {list.map((session) => (
              <tr key={session.id} data-testid={`session-${session.id}`}>
                {manage ? (
                  <td>
                    <input
                      type="checkbox"
                      aria-label={t('config.sessions.selectOne', { user: userName(session.userId) })}
                      checked={selected.has(session.id)}
                      onChange={(event) => {
                        const on = event.target.checked;
                        setSelected((current) => {
                          const next = new Set(current);
                          if (on) {
                            next.add(session.id);
                          } else {
                            next.delete(session.id);
                          }
                          return next;
                        });
                      }}
                    />
                  </td>
                ) : null}
                <td>
                  <TabLink to={`/config/users/${encodeURIComponent(session.userId)}`}>
                    {userName(session.userId)}
                  </TabLink>
                </td>
                <td>{t(`config.users.clientKinds.${session.clientKind}`)}</td>
                <td>
                  <bdi>{workstation(session)}</bdi>
                </td>
                <td>
                  <span dir="ltr">{session.remoteIp ?? ''}</span>
                </td>
                <td>{when(session.createdAt)}</td>
                <td>{when(session.lastActivityAt)}</td>
                <td>{session.side === undefined ? '' : t(`config.sessions.side.${session.side}`)}</td>
                {manage ? (
                  <td>
                    <button
                      type="button"
                      className={buttonClass}
                      aria-label={t('config.sessions.signOutOne', { user: userName(session.userId) })}
                      onClick={() => {
                        setSigningOut([session]);
                      }}
                    >
                      {t('config.sessions.signOut')}
                    </button>
                  </td>
                ) : null}
              </tr>
            ))}
          </tbody>
        </table>
      )}
      {signingOut === undefined ? null : (
        <SignOutDialog
          sessions={signingOut}
          onClose={(done) => {
            setSigningOut(undefined);
            if (done) {
              setSelected(new Set());
            }
          }}
        />
      )}
    </div>
  );
}

/** `/config/sessions` (UIF §11, `admin.sessions.view`): every user's active sessions. */
export function SessionsPage() {
  const t = useT('app');
  return (
    <ConfigPage path="/config/sessions" title={t('config.sections.sessions')}>
      <SessionsTable />
    </ConfigPage>
  );
}
