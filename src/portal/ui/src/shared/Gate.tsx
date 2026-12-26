import { useT } from '@watchpoint/i18n';
import { type ReactNode, useEffect } from 'react';
import type { Me, Session } from '../api.ts';
import { Button, Problem } from './forms.tsx';
import { Card, Loading } from './Frame.tsx';
import { MeContext, useSession } from './session.tsx';

/** Leaves for the other page of the portal, which has code of its own. */
const leave = (address: string) => window.location.replace(address);

/** Shows `children` to a person of this page who is signed in, and the sign-in to everybody else. */
export function Gate({
  staff,
  signIn,
  children,
  go = leave,
}: {
  staff: boolean;
  signIn: (session: Session) => ReactNode;
  children: ReactNode;
  go?: (address: string) => void;
}) {
  const t = useT();
  const session = useSession();
  const me = session.data?.stage === 'complete' ? session.data.user : null;
  const elsewhere = me !== null && isStaff(me) !== staff;
  useEffect(() => {
    if (elsewhere) {
      go(staff ? '/' : '/staff');
    }
  }, [elsewhere, go, staff]);

  if (session.data === undefined) {
    return (
      <Card title={t('frame.name')}>
        {session.error === null ? (
          <Loading />
        ) : (
          <>
            <Problem error={session.error} />
            <Button onClick={() => void session.refetch()}>{t('frame.tryAgain')}</Button>
          </>
        )}
      </Card>
    );
  }
  if (me === null) {
    return signIn(session.data);
  }
  return elsewhere ? <Loading /> : <MeContext value={me}>{children}</MeContext>;
}

/** Only the company's staff belongs to no organisation. */
const isStaff = (me: Me) => me.organisationId === null;
