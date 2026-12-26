import { useQuery, useQueryClient } from '@tanstack/react-query';
import { useT } from '@watchpoint/i18n';
import { type FormEvent, type ReactNode, useState } from 'react';
import { Link, useNavigate, useParams } from 'react-router';
import { PortalError, type Schema, result } from '../api.ts';
import { Button, Checkbox, Choice, Done, Field, Problem, Search, useAction } from '../shared/forms.tsx';
import { Loading, Title } from '../shared/Frame.tsx';
import { PeopleOf } from '../shared/People.tsx';
import { may, useApi, useMe } from '../shared/session.tsx';
import { More, Row, Table, usePages } from '../shared/Table.tsx';
import { OrganisationField } from './OrderWork.tsx';

type Organisation = Schema['OrganisationView'];
type Kind = NonNullable<Schema['OrganisationKind']>;

/** Customers and partners. */
export function Organisations() {
  const t = useT();
  const api = useApi();
  const me = useMe();
  const [search, setSearch] = useState('');
  const organisations = usePages(
    ['organisations', 'list', search],
    (after: string | undefined) =>
      result(
        api.client.GET('/api/v1/organisations', {
          params: { query: { ...(search && { search }), ...(after && { after }) } },
        }),
      ),
    (last) => last.id,
  );
  const lines = organisations.data?.pages.flat() ?? [];
  return (
    <>
      <Title>{t('organisations.title')}</Title>
      {may(me, 'writeOrganisations') && (
        <Link to="/customers/new" className="self-start underline">
          {t('organisations.add')}
        </Link>
      )}
      <Search label={t('organisations.search')} search={setSearch} />
      {organisations.error !== null && <Problem error={organisations.error} />}
      {organisations.isPending ? (
        <Loading />
      ) : lines.length === 0 ? (
        organisations.error === null && <p>{t('organisations.none')}</p>
      ) : (
        <Table
          label={t('organisations.title')}
          columns={[t('sites.name'), t('organisations.reference'), t('organisations.kind'), t('requests.state')]}
        >
          {lines.map((organisation) => (
            <Row
              key={organisation.id}
              cells={[
                <Link key="name" to={`/customers/${organisation.id}`} className="underline">
                  <bdi>{organisation.name}</bdi>
                </Link>,
                <bdi key="reference">{organisation.reference}</bdi>,
                t(`organisations.kinds.${organisation.kind}`),
                t(organisation.disabled ? 'people.disabled' : 'people.active'),
              ]}
            />
          ))}
        </Table>
      )}
      <More pages={organisations} />
    </>
  );
}

export function NewOrganisation() {
  const t = useT();
  const api = useApi();
  const queries = useQueryClient();
  const navigate = useNavigate();
  const [kind, setKind] = useState<Kind>('customer');
  const [reference, setReference] = useState('');
  const [name, setName] = useState('');
  const [requireSecondFactor, setRequireSecondFactor] = useState(false);
  const { busy, error, run } = useAction();
  const submit = (event: FormEvent) => {
    event.preventDefault();
    void run(async () => {
      const added = await result(
        api.client.POST('/api/v1/organisations', {
          body: { kind, reference: reference.trim(), name: name.trim(), requireSecondFactor },
        }),
      );
      await queries.invalidateQueries({ queryKey: ['organisations'] });
      await navigate(`/customers/${added.id}`);
    });
  };
  return (
    <>
      <Title>{t('organisations.add')}</Title>
      <form className="flex max-w-md flex-col gap-4" onSubmit={submit}>
        <Choice label={t('organisations.kind')} value={kind} onChange={(event) => setKind(event.target.value as Kind)}>
          <option value="customer">{t('organisations.kinds.customer')}</option>
          <option value="partner">{t('organisations.kinds.partner')}</option>
        </Choice>
        <Field
          label={t('organisations.reference')}
          hint={t('organisations.referenceHint')}
          required
          maxLength={50}
          value={reference}
          onChange={(event) => setReference(event.target.value)}
        />
        <Field
          label={t('sites.name')}
          required
          maxLength={200}
          value={name}
          onChange={(event) => setName(event.target.value)}
        />
        {kind === 'customer' && (
          <Checkbox
            label={t('organisations.requireSecondFactor')}
            checked={requireSecondFactor}
            onChange={setRequireSecondFactor}
          />
        )}
        {error !== undefined && <Problem error={error} />}
        <div>
          <Button type="submit" disabled={busy}>
            {t('people.save')}
          </Button>
        </div>
      </form>
    </>
  );
}

/** Loads the organisation that the address names, for the pages of it and of its people. */
export function OfOrganisation({ children }: { children: (organisation: Organisation) => ReactNode }) {
  const t = useT();
  const api = useApi();
  const { organisation: id = '' } = useParams();
  const organisation = useQuery({
    queryKey: ['organisations', id],
    queryFn: () => result(api.client.GET('/api/v1/organisations/{id}', { params: { path: { id } } })),
  });
  if (organisation.data === undefined) {
    return (
      <>
        <Title>{t('organisations.title')}</Title>
        {organisation.error !== null ? <Problem error={organisation.error} /> : <Loading />}
      </>
    );
  }
  return children(organisation.data);
}

export function OrganisationPage({ organisation }: { organisation: Organisation }) {
  const t = useT();
  const me = useMe();
  return (
    <>
      <Title>{organisation.name}</Title>
      <p>
        {t(`organisations.kinds.${organisation.kind}`)} · {t('organisations.reference')}:{' '}
        <bdi>{organisation.reference}</bdi>
      </p>
      {may(me, 'writeOrganisations') && <OrganisationForm key={organisation.id} organisation={organisation} />}
      {organisation.customers && <Customers partner={organisation} customers={organisation.customers} />}
      {may(me, 'readUsers') && (
        <section aria-labelledby="people" className="flex flex-col gap-3">
          <h2 id="people" className="font-semibold">
            {t('people.title')}
          </h2>
          <PeopleOf of={organisation} />
        </section>
      )}
    </>
  );
}

function OrganisationForm({ organisation }: { organisation: Organisation }) {
  const t = useT();
  const api = useApi();
  const queries = useQueryClient();
  const [name, setName] = useState(organisation.name);
  const [requireSecondFactor, setRequireSecondFactor] = useState(organisation.requireSecondFactor);
  const [disabled, setDisabled] = useState(organisation.disabled);
  const [done, setDone] = useState(false);
  const { busy, error, run } = useAction();
  const submit = (event: FormEvent) => {
    event.preventDefault();
    setDone(false);
    void run(async () => {
      await result(
        api.client.PUT('/api/v1/organisations/{id}', {
          params: { path: { id: organisation.id } },
          body: { name: name.trim(), requireSecondFactor, disabled },
        }),
      );
      await queries.invalidateQueries({ queryKey: ['organisations'] });
      setDone(true);
    });
  };
  return (
    <form className="flex max-w-md flex-col gap-4" onSubmit={submit}>
      <Field
        label={t('sites.name')}
        required
        maxLength={200}
        value={name}
        onChange={(event) => setName(event.target.value)}
      />
      {organisation.kind === 'customer' && (
        <Checkbox
          label={t('organisations.requireSecondFactor')}
          checked={requireSecondFactor}
          onChange={setRequireSecondFactor}
        />
      )}
      <Checkbox label={t('organisations.disable')} checked={disabled} onChange={setDisabled} />
      {done && <Done>{t('people.saved')}</Done>}
      {error !== undefined && <Problem error={error} />}
      <div>
        <Button type="submit" disabled={busy}>
          {t('people.save')}
        </Button>
      </div>
    </form>
  );
}

/** The customers that a partner looks after: it sees their sites, licences and requests. */
function Customers({
  partner,
  customers,
}: {
  partner: Organisation;
  customers: readonly Schema['OrganisationName'][];
}) {
  const t = useT();
  const api = useApi();
  const queries = useQueryClient();
  const writes = may(useMe(), 'writeOrganisations');
  const [reference, setReference] = useState('');
  const { busy, error, run } = useAction();
  const change = (work: () => Promise<unknown>) =>
    void run(async () => {
      await work();
      setReference('');
      await queries.invalidateQueries({ queryKey: ['organisations'] });
    });
  const path = (customer: string) => ({ params: { path: { partner: partner.id, customer } } });
  const add = async () => {
    const wanted = reference.trim();
    const found = await result(
      api.client.GET('/api/v1/organisations', { params: { query: { kind: 'customer', search: wanted } } }),
    );
    const customer = found.find((one) => one.reference === wanted);
    if (customer === undefined) {
      throw new PortalError(404, 'portal.not_found');
    }
    await result(api.client.PUT('/api/v1/organisations/{partner}/customers/{customer}', path(customer.id)));
  };
  return (
    <section aria-labelledby="customers" className="flex flex-col gap-3">
      <h2 id="customers" className="font-semibold">
        {t('organisations.customersOf')}
      </h2>
      {customers.length === 0 ? (
        <p>{t('organisations.noCustomers')}</p>
      ) : (
        <Table
          label={t('organisations.customersOf')}
          columns={[t('sites.name'), t('organisations.reference'), ...(writes ? [t('organisations.change')] : [])]}
        >
          {customers.map((customer) => (
            <Row
              key={customer.id}
              cells={[
                <Link key="name" to={`/customers/${customer.id}`} className="underline">
                  <bdi>{customer.name}</bdi>
                </Link>,
                <bdi key="reference">{customer.reference}</bdi>,
                ...(writes
                  ? [
                      <Button
                        key="remove"
                        look="quiet"
                        disabled={busy}
                        aria-label={t('organisations.removeOne', { name: customer.name })}
                        onClick={() =>
                          change(() =>
                            result(
                              api.client.DELETE(
                                '/api/v1/organisations/{partner}/customers/{customer}',
                                path(customer.id),
                              ),
                            ),
                          )
                        }
                      >
                        {t('organisations.remove')}
                      </Button>,
                    ]
                  : []),
              ]}
            />
          ))}
        </Table>
      )}
      {error !== undefined && <Problem error={error} />}
      {writes && (
        <form
          className="flex max-w-xl flex-wrap items-end gap-3"
          onSubmit={(event) => {
            event.preventDefault();
            change(add);
          }}
        >
          <div className="grow">
            <OrganisationField
              label={t('orderNew.customer')}
              kind="customer"
              required
              value={reference}
              onChange={(event) => setReference(event.target.value)}
            />
          </div>
          <Button type="submit" look="quiet" disabled={busy}>
            {t('organisations.addCustomer')}
          </Button>
        </form>
      )}
    </section>
  );
}
