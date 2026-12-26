import { useQuery, useQueryClient } from '@tanstack/react-query';
import { useT } from '@watchpoint/i18n';
import { type FormEvent, useState } from 'react';
import { Link, useLocation, useNavigate, useParams } from 'react-router';
import { type Schema, result } from '../api.ts';
import { Button, Checkbox, Choice, Confirm, Done, Field, Problem, useAction } from './forms.tsx';
import { Loading, Title } from './Frame.tsx';
import { languages } from './language.ts';
import { may, useApi, useMe } from './session.tsx';
import { More, Table, usePages } from './Table.tsx';

type User = Schema['UserView'];

const staffRoles = ['staff.sales', 'staff.licensing', 'staff.admin', 'staff.viewer'];

type Organisation = Schema['OrganisationView'];

/** Whose accounts: those of `of` for the staff, otherwise the own organisation's, or the staff's. */
function useScope(of: Organisation | undefined) {
  const me = useMe();
  const organisationId = of?.id ?? me.organisationId;
  const staff = organisationId === null;
  const kind = of?.kind ?? (me.roles.some((role) => role.startsWith('partner.')) ? 'partner' : 'customer');
  return {
    staff,
    organisationId,
    roles: staff ? staffRoles : [`${kind}.admin`, `${kind}.user`],
    key: ['people', organisationId],
    /** Where the pages of these accounts are. */
    at: of === undefined ? '/people' : `/customers/${of.id}/people`,
    writes: may(me, staff ? 'writeStaff' : 'writeUsers'),
  };
}

export function People() {
  const t = useT();
  const { staff } = useScope(undefined);
  return (
    <>
      <Title>{t(staff ? 'people.staffTitle' : 'people.title')}</Title>
      <PeopleOf />
    </>
  );
}

/** The accounts themselves, for a page that has its own title. */
export function PeopleOf({ of }: { of?: Organisation }) {
  const t = useT();
  const api = useApi();
  const { staff, key, at, writes } = useScope(of);
  const people = usePages(
    key,
    (after: string | undefined) =>
      result(
        api.client.GET('/api/v1/users', {
          params: { query: { staff, ...(of && { organisation: of.id }), ...(after && { after }) } },
        }),
      ),
    (last) => last.id,
  );
  const users = people.data?.pages.flat() ?? [];
  return (
    <>
      {staff && <p>{t('people.staffText')}</p>}
      {!staff && writes && (
        <Link to={`${at}/new`} className="self-start underline">
          {t('people.add')}
        </Link>
      )}
      {people.error !== null && <Problem error={people.error} />}
      {people.isPending ? (
        <Loading />
      ) : (
        <Table
          label={t(staff ? 'people.staffTitle' : 'people.title')}
          columns={['name', 'email', 'roles', 'secondFactor', 'state'].map((column) => t(`people.${column}`))}
        >
          {users.map((user) => (
            <tr key={user.id} className="border-b border-wp-border">
              <td className="p-2">
                {writes ? (
                  <Link to={`${at}/${user.id}`} className="underline">
                    <bdi>{user.displayName}</bdi>
                  </Link>
                ) : (
                  <bdi>{user.displayName}</bdi>
                )}
              </td>
              <td className="p-2">
                <bdi>{user.email}</bdi>
              </td>
              <td className="p-2">
                {user.roles.length === 0 ? t('people.noRole') : user.roles.map((role) => t(`role.${role}`)).join(', ')}
              </td>
              <td className="p-2">
                {staff ? t('people.byProvider') : t(user.secondFactor ? 'people.on' : 'people.off')}
              </td>
              <td className="p-2">{t(user.disabled ? 'people.disabled' : 'people.active')}</td>
            </tr>
          ))}
        </Table>
      )}
      <More pages={people} />
    </>
  );
}

function RoleChoice({
  roles,
  chosen,
  onChange,
}: {
  roles: readonly string[];
  chosen: readonly string[];
  onChange: (roles: string[]) => void;
}) {
  const t = useT();
  return (
    <fieldset className="flex flex-col gap-1">
      <legend className="text-sm font-medium">{t('people.roles')}</legend>
      {roles.map((role) => (
        <Checkbox
          key={role}
          label={t(`role.${role}`)}
          checked={chosen.includes(role)}
          onChange={(on) => onChange(on ? [...chosen, role] : chosen.filter((other) => other !== role))}
        />
      ))}
    </fieldset>
  );
}

function MailLanguage({ value, onChange }: { value: string; onChange: (value: string) => void }) {
  const t = useT();
  return (
    <Choice label={t('people.language')} value={value} onChange={(event) => onChange(event.target.value)}>
      {languages.map((language) => (
        <option key={language} value={language} lang={language}>
          {new Intl.DisplayNames([language], { type: 'language' }).of(language)}
        </option>
      ))}
    </Choice>
  );
}

export function NewPerson({ of }: { of?: Organisation }) {
  const t = useT();
  const api = useApi();
  const queries = useQueryClient();
  const navigate = useNavigate();
  const { organisationId, roles, key, at } = useScope(of);
  const [email, setEmail] = useState('');
  const [displayName, setDisplayName] = useState('');
  const [language, setLanguage] = useState<string>('en');
  const [chosen, setChosen] = useState<string[]>([]);
  const { busy, error, run } = useAction();
  if (organisationId === null) {
    return null; // the company's provider brings the accounts of the staff
  }
  const submit = (event: FormEvent) => {
    event.preventDefault();
    void run(async () => {
      const user = await result(
        api.client.POST('/api/v1/users', {
          body: { organisationId, email: email.trim(), displayName: displayName.trim(), language, roles: chosen },
        }),
      );
      await queries.invalidateQueries({ queryKey: key });
      await navigate(`${at}/${user.id}`, { state: { invited: true } });
    });
  };
  return (
    <>
      <Title>{t('people.add')}</Title>
      <form className="flex max-w-md flex-col gap-4" onSubmit={submit}>
        <p>{t('people.addText')}</p>
        <Field
          label={t('people.name')}
          required
          maxLength={200}
          value={displayName}
          onChange={(event) => setDisplayName(event.target.value)}
        />
        <Field
          label={t('people.email')}
          type="email"
          required
          value={email}
          onChange={(event) => setEmail(event.target.value)}
        />
        <MailLanguage value={language} onChange={setLanguage} />
        <RoleChoice roles={roles} chosen={chosen} onChange={setChosen} />
        {error !== undefined && <Problem error={error} />}
        <Button type="submit" disabled={busy || chosen.length === 0}>
          {t('people.invite')}
        </Button>
      </form>
    </>
  );
}

/** One account: its data, a new link by e-mail, and the reset of the second factor. */
export function Person({ of }: { of?: Organisation }) {
  const t = useT();
  const api = useApi();
  const { id = '' } = useParams();
  const { key } = useScope(of);
  const user = useQuery({
    queryKey: [...key, id],
    queryFn: () => result(api.client.GET('/api/v1/users/{id}', { params: { path: { id } } })),
  });
  if (user.data !== undefined) {
    return <PersonForm key={id} user={user.data} of={of} />;
  }
  return (
    <>
      <Title>{t('people.person')}</Title>
      {user.error !== null ? <Problem error={user.error} /> : <Loading />}
    </>
  );
}

function PersonForm({ user, of }: { user: User; of: Organisation | undefined }) {
  const t = useT();
  const api = useApi();
  const me = useMe();
  const queries = useQueryClient();
  const { staff, roles, key } = useScope(of);
  const invited = (useLocation().state as { invited?: boolean } | null)?.invited === true;
  const own = user.id === me.id;
  const [displayName, setDisplayName] = useState(user.displayName);
  const [language, setLanguage] = useState(user.language);
  const [chosen, setChosen] = useState<string[]>([...user.roles]);
  const [disabled, setDisabled] = useState(user.disabled);
  const [done, setDone] = useState(invited ? 'people.invited' : undefined);
  const { busy, error, run } = useAction();
  const path = { params: { path: { id: user.id } } };
  const change = (work: () => Promise<unknown>, text: string) => {
    setDone(undefined);
    void run(async () => {
      await work();
      await queries.invalidateQueries({ queryKey: key });
      setDone(text);
    });
  };
  const submit = (event: FormEvent) => {
    event.preventDefault();
    change(
      () =>
        result(
          api.client.PUT('/api/v1/users/{id}', {
            ...path,
            body: { displayName: displayName.trim(), language, roles: chosen, disabled },
          }),
        ),
      'people.saved',
    );
  };
  return (
    <>
      <Title>{user.displayName}</Title>
      {user.email !== null && <bdi>{user.email}</bdi>}
      {done !== undefined && <Done>{t(done)}</Done>}
      {error !== undefined && <Problem error={error} />}
      <form className="flex max-w-md flex-col gap-4" onSubmit={submit}>
        <Field
          label={t('people.name')}
          required
          maxLength={200}
          value={displayName}
          onChange={(event) => setDisplayName(event.target.value)}
        />
        <MailLanguage value={language} onChange={setLanguage} />
        {own ? (
          <p className="text-wp-text-muted">{t('people.own')}</p>
        ) : (
          <>
            <RoleChoice roles={roles} chosen={chosen} onChange={setChosen} />
            <Checkbox label={t('people.disable')} checked={disabled} onChange={setDisabled} />
          </>
        )}
        <Button type="submit" disabled={busy || (!staff && chosen.length === 0)}>
          {t('people.save')}
        </Button>
      </form>
      {!staff && !own && (
        <section className="flex max-w-md flex-col gap-3 border-t border-wp-border pt-4">
          <Button
            look="quiet"
            disabled={busy || user.disabled}
            onClick={() =>
              change(() => result(api.client.POST('/api/v1/users/{id}/invitation', path)), 'people.linkSent')
            }
          >
            {t('people.sendLink')}
          </Button>
          {user.secondFactor && (
            <Confirm
              action={t('people.reset')}
              text={t('people.resetText')}
              yes={t('people.resetYes')}
              disabled={busy}
              onYes={() =>
                change(() => result(api.client.DELETE('/api/v1/users/{id}/second-factor', path)), 'people.resetDone')
              }
            />
          )}
        </section>
      )}
    </>
  );
}
