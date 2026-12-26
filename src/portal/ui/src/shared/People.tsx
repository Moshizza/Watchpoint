import { useInfiniteQuery, useQuery, useQueryClient } from '@tanstack/react-query';
import { useT } from '@watchpoint/i18n';
import { type FormEvent, useState } from 'react';
import { Link, useLocation, useNavigate, useParams } from 'react-router';
import { type Schema, result } from '../api.ts';
import { Button, Choice, Done, Field, Problem, useAction } from './forms.tsx';
import { Loading, Title } from './Frame.tsx';
import { languages } from './language.ts';
import { useApi, useMe } from './session.tsx';

type User = Schema['UserView'];

/** As many as the portal gives at once. */
const pageSize = 100;
const staffRoles = ['staff.sales', 'staff.licensing', 'staff.admin', 'staff.viewer'];

/** Whose accounts: the own organisation's, or the staff's. */
function useScope() {
  const me = useMe();
  const staff = me.organisationId === null;
  const kind = me.roles.some((role) => role.startsWith('partner.')) ? 'partner' : 'customer';
  return {
    staff,
    organisationId: me.organisationId,
    roles: staff ? staffRoles : [`${kind}.admin`, `${kind}.user`],
    key: ['people'],
  };
}

function usePeople() {
  const api = useApi();
  const { staff, key } = useScope();
  return useInfiniteQuery({
    queryKey: key,
    initialPageParam: undefined as string | undefined,
    queryFn: ({ pageParam }) =>
      result(
        api.client.GET('/api/v1/users', {
          params: { query: { staff, ...(pageParam === undefined ? {} : { after: pageParam }) } },
        }),
      ),
    getNextPageParam: (last) => (last.length === pageSize ? last.at(-1)?.id : undefined),
  });
}

export function People() {
  const t = useT();
  const { staff } = useScope();
  const people = usePeople();
  const users = people.data?.pages.flat() ?? [];
  return (
    <>
      <Title>{t(staff ? 'people.staffTitle' : 'people.title')}</Title>
      {staff ? (
        <p>{t('people.staffText')}</p>
      ) : (
        <Link to="/people/new" className="self-start underline">
          {t('people.add')}
        </Link>
      )}
      {people.error !== null && <Problem error={people.error} />}
      {people.isPending ? (
        <Loading />
      ) : (
        <div className="overflow-x-auto">
          <table className="w-full text-start">
            <thead>
              <tr className="border-b border-wp-border">
                {['name', 'email', 'roles', 'secondFactor', 'state'].map((column) => (
                  <th key={column} scope="col" className="p-2 text-start">
                    {t(`people.${column}`)}
                  </th>
                ))}
              </tr>
            </thead>
            <tbody>
              {users.map((user) => (
                <tr key={user.id} className="border-b border-wp-border">
                  <td className="p-2">
                    <Link to={`/people/${user.id}`} className="underline">
                      <bdi>{user.displayName}</bdi>
                    </Link>
                  </td>
                  <td className="p-2">
                    <bdi>{user.email}</bdi>
                  </td>
                  <td className="p-2">
                    {user.roles.length === 0
                      ? t('people.noRole')
                      : user.roles.map((role) => t(`role.${role}`)).join(', ')}
                  </td>
                  <td className="p-2">
                    {staff ? t('people.byProvider') : t(user.secondFactor ? 'people.on' : 'people.off')}
                  </td>
                  <td className="p-2">{t(user.disabled ? 'people.disabled' : 'people.active')}</td>
                </tr>
              ))}
            </tbody>
          </table>
        </div>
      )}
      {people.hasNextPage && (
        <Button look="quiet" disabled={people.isFetchingNextPage} onClick={() => void people.fetchNextPage()}>
          {t('people.more')}
        </Button>
      )}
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
        <label key={role} className="flex items-center gap-2">
          <input
            type="checkbox"
            checked={chosen.includes(role)}
            onChange={(event) =>
              onChange(event.target.checked ? [...chosen, role] : chosen.filter((other) => other !== role))
            }
          />
          {t(`role.${role}`)}
        </label>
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

export function NewPerson() {
  const t = useT();
  const api = useApi();
  const queries = useQueryClient();
  const navigate = useNavigate();
  const { organisationId, roles, key } = useScope();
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
      await navigate(`/people/${user.id}`, { state: { invited: true } });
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
export function Person() {
  const t = useT();
  const api = useApi();
  const { id = '' } = useParams();
  const { key } = useScope();
  const user = useQuery({
    queryKey: [...key, id],
    queryFn: () => result(api.client.GET('/api/v1/users/{id}', { params: { path: { id } } })),
  });
  if (user.data !== undefined) {
    return <PersonForm key={id} user={user.data} />;
  }
  return (
    <>
      <Title>{t('people.person')}</Title>
      {user.error !== null ? <Problem error={user.error} /> : <Loading />}
    </>
  );
}

function PersonForm({ user }: { user: User }) {
  const t = useT();
  const api = useApi();
  const me = useMe();
  const queries = useQueryClient();
  const { staff, roles, key } = useScope();
  const invited = (useLocation().state as { invited?: boolean } | null)?.invited === true;
  const own = user.id === me.id;
  const [displayName, setDisplayName] = useState(user.displayName);
  const [language, setLanguage] = useState(user.language);
  const [chosen, setChosen] = useState<string[]>([...user.roles]);
  const [disabled, setDisabled] = useState(user.disabled);
  const [done, setDone] = useState(invited ? 'people.invited' : undefined);
  const [asked, setAsked] = useState(false);
  const { busy, error, run } = useAction();
  const path = { params: { path: { id: user.id } } };
  const change = (work: () => Promise<unknown>, text: string) => {
    setDone(undefined);
    setAsked(false);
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
            <label className="flex items-center gap-2">
              <input type="checkbox" checked={disabled} onChange={(event) => setDisabled(event.target.checked)} />
              {t('people.disable')}
            </label>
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
          {user.secondFactor && !asked && (
            <Button look="danger" disabled={busy} onClick={() => setAsked(true)}>
              {t('people.reset')}
            </Button>
          )}
          {asked && (
            <div role="group" aria-label={t('people.reset')} className="flex flex-col gap-3">
              <p>{t('people.resetText')}</p>
              <Button
                look="danger"
                disabled={busy}
                onClick={() =>
                  change(() => result(api.client.DELETE('/api/v1/users/{id}/second-factor', path)), 'people.resetDone')
                }
              >
                {t('people.resetYes')}
              </Button>
              <Button look="quiet" onClick={() => setAsked(false)}>
                {t('people.resetNo')}
              </Button>
            </div>
          )}
        </section>
      )}
    </>
  );
}
