import { useT } from '@watchpoint/i18n';
import { Route, Routes, useLocation } from 'react-router';
import type { Session } from '../api.ts';
import { Card, Frame, Title } from '../shared/Frame.tsx';
import { Gate } from '../shared/Gate.tsx';
import { NotFound } from '../shared/NotFound.tsx';
import { People, Person } from '../shared/People.tsx';
import { may, useMe } from '../shared/session.tsx';

/** The page of the company's staff (spec LPT §9.1). */
export function StaffPages({ go }: { go?: (address: string) => void }) {
  return (
    <Gate staff signIn={(session) => <StaffSignIn session={session} />} {...(go === undefined ? {} : { go })}>
      <SignedIn />
    </Gate>
  );
}

function StaffSignIn({ session }: { session: Session }) {
  const t = useT();
  const refused = new URLSearchParams(useLocation().search).has('refused');
  return (
    <Card title={t('staff.signIn')}>
      {refused && (
        <p
          role="alert"
          className="rounded-md border border-wp-state-alarm bg-wp-state-alarm-bg px-3 py-2 text-wp-state-alarm-fg"
        >
          {t('staff.refused')}
        </p>
      )}
      {session.staffSignIn ? (
        <a
          href="/api/v1/session/staff"
          className="rounded-md bg-wp-accent px-4 py-2 text-center font-medium text-wp-accent-fg"
        >
          {t('staff.go')}
        </a>
      ) : (
        <p>{t('staff.notSet')}</p>
      )}
      <a href="/" className="underline">
        {t('staff.toCustomers')}
      </a>
    </Card>
  );
}

function SignedIn() {
  const t = useT();
  const me = useMe();
  const people = may(me, 'writeStaff');
  return (
    <Frame
      entries={[
        { to: '/', label: t('menu.start') },
        ...(people ? [{ to: '/people', label: t('people.staffTitle') }] : []),
      ]}
    >
      <Routes>
        <Route path="/" element={<Start />} />
        {people && (
          <>
            <Route path="/people" element={<People />} />
            <Route path="/people/:id" element={<Person />} />
          </>
        )}
        <Route path="*" element={<NotFound />} />
      </Routes>
    </Frame>
  );
}

function Start() {
  const t = useT();
  const me = useMe();
  return (
    <>
      <Title>{t('staff.title')}</Title>
      <p>{t('start.hello', { name: me.displayName })}</p>
      <p>
        {me.roles.length === 0
          ? t('staff.noRole')
          : t('staff.roles', { roles: me.roles.map((role) => t(`role.${role}`)).join(', ') })}
      </p>
    </>
  );
}
