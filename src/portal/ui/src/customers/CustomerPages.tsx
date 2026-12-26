import { useT } from '@watchpoint/i18n';
import { useState } from 'react';
import { Link, Route, Routes } from 'react-router';
import { Done } from '../shared/forms.tsx';
import { Frame, Title } from '../shared/Frame.tsx';
import { Gate } from '../shared/Gate.tsx';
import { NotFound } from '../shared/NotFound.tsx';
import { Forgotten, SetPassword } from '../shared/Password.tsx';
import { NewPerson, People, Person } from '../shared/People.tsx';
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
  return (
    <Frame
      entries={[
        { to: '/', label: t('menu.start') },
        ...(people ? [{ to: '/people', label: t('people.title') }] : []),
        { to: '/account', label: t('menu.account') },
      ]}
    >
      <Routes>
        <Route path="/" element={<Start people={people} />} />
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

function Start({ people }: { people: boolean }) {
  const t = useT();
  const me = useMe();
  return (
    <>
      <Title>{t('start.title')}</Title>
      <p>{t('start.hello', { name: me.displayName })}</p>
      <ul className="flex list-disc flex-col gap-1 ps-6">
        {people && (
          <li>
            <Link to="/people" className="underline">
              {t('people.title')}
            </Link>
          </li>
        )}
        <li>
          <Link to="/account" className="underline">
            {t('menu.account')}
          </Link>
        </li>
      </ul>
    </>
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
    </>
  );
}
