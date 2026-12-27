import { useT } from '@watchpoint/i18n';
import { Link, Route, Routes, useLocation } from 'react-router';
import type { Session } from '../api.ts';
import { Card, Frame, Title } from '../shared/Frame.tsx';
import { Gate } from '../shared/Gate.tsx';
import { NotFound } from '../shared/NotFound.tsx';
import { OrderPage, Orders } from '../shared/Orders.tsx';
import { NewPerson, People, Person } from '../shared/People.tsx';
import { may, useMe } from '../shared/session.tsx';
import { SitePage, Sites } from '../shared/Sites.tsx';
import { Audit, Programs } from './Administration.tsx';
import { Flags } from './Flags.tsx';
import { Licences, Revoke } from './Licences.tsx';
import { CancelOrder, ImportOrders, NewOrder, ReplaceCode } from './OrderWork.tsx';
import { NewOrganisation, OfOrganisation, OrganisationPage, Organisations } from './Organisations.tsx';
import { EditProduct, Products } from './Products.tsx';
import { Reports } from './Reports.tsx';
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
  const sells = may(me, 'writeOrders');
  return (
    <Frame
      entries={[
        { to: '/', label: t(queue ? 'queue.title' : 'menu.start') },
        ...(may(me, 'readSites') ? [{ to: '/sites', label: t('sites.title') }] : []),
        ...(may(me, 'readLicences') ? [{ to: '/licences', label: t('licences.title') }] : []),
        ...(reviews ? [{ to: '/flags', label: t('flags.title') }] : []),
        ...(may(me, 'readOrders') ? [{ to: '/orders', label: t('orders.title') }] : []),
        ...(may(me, 'readOrganisations') ? [{ to: '/customers', label: t('organisations.title') }] : []),
        ...(sells ? [{ to: '/products', label: t('products.title') }] : []),
        ...(may(me, 'readReports') ? [{ to: '/reports', label: t('reports.title') }] : []),
        ...(people ? [{ to: '/people', label: t('people.staffTitle') }] : []),
        ...(may(me, 'writeSettings') ? [{ to: '/programs', label: t('programs.title') }] : []),
        ...(may(me, 'readAudit') ? [{ to: '/audit', label: t('audit.title') }] : []),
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
        {may(me, 'readOrders') && (
          <>
            <Route path="/orders" element={<Orders>{may(me, 'importOrders') && <EnterOrders />}</Orders>} />
            <Route
              path="/orders/:id"
              element={
                sells ? (
                  <OrderPage
                    more={(order) => <CancelOrder order={order} />}
                    moreOfSite={(order, site) => <ReplaceCode order={order} site={site} />}
                  />
                ) : (
                  <OrderPage />
                )
              }
            />
          </>
        )}
        {may(me, 'importOrders') && (
          <>
            <Route path="/orders/new" element={<NewOrder />} />
            <Route path="/orders/import" element={<ImportOrders />} />
          </>
        )}
        {may(me, 'readOrganisations') && (
          <>
            <Route path="/customers" element={<Organisations />} />
            <Route
              path="/customers/:organisation"
              element={<OfOrganisation>{(one) => <OrganisationPage organisation={one} />}</OfOrganisation>}
            />
          </>
        )}
        {may(me, 'writeOrganisations') && <Route path="/customers/new" element={<NewOrganisation />} />}
        {may(me, 'writeUsers') && (
          <>
            <Route
              path="/customers/:organisation/people/new"
              element={<OfOrganisation>{(one) => <NewPerson of={one} />}</OfOrganisation>}
            />
            <Route
              path="/customers/:organisation/people/:id"
              element={<OfOrganisation>{(one) => <Person of={one} />}</OfOrganisation>}
            />
          </>
        )}
        {sells && (
          <>
            <Route path="/products" element={<Products />} />
            <Route path="/products/new" element={<EditProduct />} />
            <Route path="/products/change/:code" element={<EditProduct />} />
          </>
        )}
        {may(me, 'readReports') && <Route path="/reports" element={<Reports />} />}
        {may(me, 'writeSettings') && <Route path="/programs" element={<Programs />} />}
        {may(me, 'readAudit') && <Route path="/audit" element={<Audit />} />}
        <Route path="*" element={<NotFound />} />
      </Routes>
    </Frame>
  );
}

function EnterOrders() {
  const t = useT();
  return (
    <p className="flex flex-wrap gap-4">
      <Link to="/orders/new" className="underline">
        {t('orderNew.title')}
      </Link>
      <Link to="/orders/import" className="underline">
        {t('orderImport.title')}
      </Link>
    </p>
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
