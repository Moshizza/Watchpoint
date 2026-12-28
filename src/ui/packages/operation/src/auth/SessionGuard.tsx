import { Fragment, useEffect, useState, type ReactNode } from 'react';
import { useT } from '@watchpoint/i18n';
import { Navigate, useLocation, useNavigate } from 'react-router';
import { useOperation } from '../app/context.tsx';
import { LockedContext } from '../shared/locked.ts';
import { readAddressState } from '../shell/address.tsx';
import { endedByNode } from '../shared/session.ts';
import { useIdle } from './idle.ts';
import { IdleLock } from './IdleLock.tsx';
import { useSession } from './useSession.ts';

/** After this long without an answer the page says that it is connecting. */
const waitingMs = 300;

/**
 * Keeps the UI behind a session: restores one from the platform's refresh token (the page says that it is connecting), sends the user back to the sign-in page
 * when the session ends (revoked, maintenance) and locks the screen after inactivity (spec UIO §4.2).
 */
export function SessionGuard(props: { children: ReactNode }) {
  const t = useT('app');
  const { auth, sessionEvents } = useOperation();
  const session = useSession();
  const location = useLocation();
  const navigate = useNavigate();
  const from = location.pathname + location.search;
  const [restored, setRestored] = useState(false);
  const [waiting, setWaiting] = useState(false);
  const [endedBy, setEndedBy] = useState<string>();
  const { view, open } = useIdle();
  // Whose pages these are: the next person does not get the page of the one before.
  const [of, setOf] = useState(session?.user?.id ?? readAddressState(location.state)?.user);
  if (session?.user?.id !== undefined && session.user.id !== of) {
    setOf(session.user.id);
  }

  useEffect(() => {
    if (session !== undefined || restored) {
      return;
    }
    let cancelled = false;
    // Mostly the answer is there at once, as after a sign-out: then the page says nothing.
    const timer = setTimeout(() => {
      setWaiting(true);
    }, waitingMs);
    void auth.resume().finally(() => {
      clearTimeout(timer);
      if (!cancelled) {
        setWaiting(false);
        setRestored(true);
      }
    });
    return () => {
      cancelled = true;
      clearTimeout(timer);
    };
  }, [auth, session, restored]);

  useEffect(
    () =>
      sessionEvents?.subscribe((reason) => {
        setEndedBy(reason);
        if (reason === 'networkNotAllowed') {
          // The session goes on when the person is back in an allowed network (spec WEB §7).
          void navigate('/sign-in', { replace: true, state: { reason, from, of } });
          return;
        }
        void auth.signOut({ ended: endedByNode.has(reason) }).finally(() => {
          void navigate('/sign-in', { replace: true, state: { reason } });
        });
      }),
    [auth, sessionEvents, navigate, from, of],
  );

  if (session === undefined) {
    if (restored) {
      return <Navigate to="/sign-in" replace state={{ from, of, reason: endedBy }} />;
    }
    return !waiting ? null : (
      <main className="flex min-h-screen items-center justify-center bg-wp-bg p-8 text-wp-text">
        <p role="status">{t('connection.connecting')}</p>
      </main>
    );
  }
  if (view === 'unknown') {
    return null; // A page that starts locked shows nothing before it knows.
  }
  return (
    <LockedContext.Provider value={view !== 'open'}>
      <Fragment key={session.user?.id}>{props.children}</Fragment>
      {view !== 'open' && <IdleLock view={view} onUnlocked={open} />}
    </LockedContext.Provider>
  );
}
