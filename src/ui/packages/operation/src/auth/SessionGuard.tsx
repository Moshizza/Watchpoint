import { useEffect, useState, type ReactNode } from 'react';
import { Navigate, useLocation, useNavigate } from 'react-router';
import { useOperation } from '../app/context.tsx';
import { LockedContext } from '../shared/locked.ts';
import { IdleLock } from './IdleLock.tsx';
import { useSession } from './useSession.ts';

/**
 * Keeps the UI behind a session: restores one from the platform's refresh token, sends the user back to the sign-in page
 * when the session ends (revoked, maintenance) and locks the screen after inactivity (spec UIO §4.2).
 */
export function SessionGuard(props: { children: ReactNode }) {
  const { auth, sessionEvents } = useOperation();
  const session = useSession();
  const location = useLocation();
  const navigate = useNavigate();
  const [restored, setRestored] = useState(false);
  const [endedBy, setEndedBy] = useState<string>();
  const [locked, setLocked] = useState(false);

  useEffect(() => {
    if (session !== undefined || restored) {
      return;
    }
    let cancelled = false;
    void auth.getAccessToken().finally(() => {
      if (!cancelled) {
        setRestored(true);
      }
    });
    return () => {
      cancelled = true;
    };
  }, [auth, session, restored]);

  useEffect(
    () =>
      sessionEvents?.subscribe((reason) => {
        setEndedBy(reason);
        void auth.signOut().finally(() => {
          void navigate('/sign-in', { replace: true, state: { reason } });
        });
      }),
    [auth, sessionEvents, navigate],
  );

  if (session === undefined) {
    return !restored ? null : (
      <Navigate to="/sign-in" replace state={{ from: location.pathname + location.search, reason: endedBy }} />
    );
  }
  return (
    <LockedContext.Provider value={locked}>
      {props.children}
      <IdleLock locked={locked} onLocked={setLocked} />
    </LockedContext.Provider>
  );
}
