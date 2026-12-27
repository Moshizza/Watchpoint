import { useT } from '@watchpoint/i18n';
import { Route, Routes, useLocation } from 'react-router';
import type { Session } from '../api.ts';
import { Card, Frame, Title } from '../shared/Frame.tsx';
import { Gate } from '../shared/Gate.tsx';
import { NotFound } from '../shared/NotFound.tsx';
import { People, Person } from '../shared/People.tsx';
import { may, useMe } from '../shared/session.tsx';
import { SitePage, Sites } from '../shared/Sites.tsx';
import { Flags } from './Flags.tsx';
import { Licences, Revoke } from './Licences.tsx';
import { Queue } from './Queue.tsx';
import { ReviewPage } from './Review.tsx';
import { SiteWork } from './SiteWork.tsx';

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
  const queue = may(me, 'readRequests');
  const reviews = may(me, 'reviewRequests');
  return (
    <Frame
      entries={[
        { to: '/', label: t(queue ? 'queue.title' : 'menu.start') },
        ...(may(me, 'readSites') ? [{ to: '/sites', label: t('sites.title') }] : []),
        ...(may(me, 'readLicences') ? [{ to: '/licences', label: t('licences.title') }] : []),
        ...(reviews ? [{ to: '/flags', label: t('flags.title') }] : []),
        ...(people ? [{ to: '/people', label: t('people.staffTitle') }] : []),
      ]}
    >
      <Routes>
        <Route path="/" element={queue ? <Queue /> : <Start />} />
        {queue && <Route path="/requests/:id" element={<ReviewPage />} />}
        {may(me, 'readSites') && (
          <>
            <Route path="/sites" element={<Sites />} />
            <Route path="/sites/:id" element={<SitePage more={(site) => <SiteWork site={site} />} />} />
          </>
        )}
        {may(me, 'readLicences') && <Route path="/licences" element={<Licences />} />}
        {may(me, 'issueLicences') && <Route path="/licences/:number/revoke" element={<Revoke />} />}
        {reviews && <Route path="/flags" element={<Flags />} />}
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

/** For somebody who has no role yet. */
function Start() {
  const t = useT();
  const me = useMe();
  return (
    <>
      <Title>{t('staff.title')}</Title>
      <p>{t('start.hello', { name: me.displayName })}</p>
      <p>{t('staff.noRole')}</p>
    </>
  );
}
