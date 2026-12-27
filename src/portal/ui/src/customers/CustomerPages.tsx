import { useT } from '@watchpoint/i18n';
import { useState } from 'react';
import { Link, Route, Routes } from 'react-router';
import { Done } from '../shared/forms.tsx';
import { Frame, Title } from '../shared/Frame.tsx';
import { Gate } from '../shared/Gate.tsx';
import { NotFound } from '../shared/NotFound.tsx';
import { Forgotten, SetPassword } from '../shared/Password.tsx';
import { NewPerson, People, Person } from '../shared/People.tsx';
import { OrderPage, Orders } from '../shared/Orders.tsx';
import { RequestPage, Requests } from '../shared/Requests.tsx';
import { SitePage, Sites } from '../shared/Sites.tsx';
import { Notifications } from './Notifications.tsx';
import { Upload } from './Upload.tsx';
import { SecondFactorSetup } from '../shared/SecondFactorSetup.tsx';
import { may, useMe } from '../shared/session.tsx';
import { SignIn } from '../shared/SignIn.tsx';

/** The page of customers and partners (spec LPT §9.1). */
export function CustomerPages({ go }: { go?: (address: string) => void }) {
  return (
    <Routes>
      <Route path="/forgotten" element={<Forgotten />} />
      <Route path="/set-password" element={<SetPassword />} />
      <Route
        path="*"
        element={
          <Gate
            staff={false}
            signIn={(session) => <SignIn stage={session.stage} />}
            {...(go === undefined ? {} : { go })}
          >
            <SignedIn />
          </Gate>
        }
      />
    </Routes>
  );
}

function SignedIn() {
  const t = useT();
  const me = useMe();
  const people = may(me, 'writeUsers');
  const orders = may(me, 'readOrders');
  const upload = may(me, 'createRequests') && (
    <Link to="/upload" className="self-start underline">
      {t('upload.title')}
    </Link>
  );
  return (
    <Frame
      entries={[
        { to: '/', label: t('sites.title') },
        { to: '/requests', label: t('requests.title') },
        ...(orders ? [{ to: '/orders', label: t('orders.title') }] : []),
        ...(people ? [{ to: '/people', label: t('people.title') }] : []),
        { to: '/account', label: t('menu.account') },
      ]}
    >
      <Routes>
        <Route path="/" element={<Sites>{upload}</Sites>} />
        <Route path="/sites/:id" element={<SitePage />} />
        <Route path="/requests" element={<Requests>{upload}</Requests>} />
        <Route path="/requests/:id" element={<RequestPage />} />
        {may(me, 'createRequests') && <Route path="/upload" element={<Upload />} />}
        {orders && (
          <>
            <Route path="/orders" element={<Orders />} />
            <Route path="/orders/:id" element={<OrderPage />} />
          </>
        )}
        <Route path="/account" element={<Account />} />
        {people && (
          <>
            <Route path="/people" element={<People />} />
            <Route path="/people/new" element={<NewPerson />} />
            <Route path="/people/:id" element={<Person />} />
          </>
        )}
        <Route path="*" element={<NotFound />} />
      </Routes>
    </Frame>
  );
}

function Account() {
  const t = useT();
  const [on, setOn] = useState(false);
  return (
    <>
      <Title>{t('menu.account')}</Title>
      <section className="flex max-w-md flex-col gap-3">
        <h2 className="font-semibold">{t('account.password')}</h2>
        <p>{t('account.passwordText')}</p>
        <Link to="/forgotten" className="underline">
          {t('account.passwordLink')}
        </Link>
      </section>
      <section className="flex max-w-md flex-col gap-3">
        <h2 className="font-semibold">{t('secondFactor.title')}</h2>
        {on ? <Done>{t('secondFactor.isOn')}</Done> : <SecondFactorSetup onDone={() => setOn(true)} />}
      </section>
      <Notifications />
    </>
  );
}
