import { useQuery, useQueryClient } from '@tanstack/react-query';
import { useT } from '@watchpoint/i18n';
import { type FormEvent, useId, useState } from 'react';
import { Link } from 'react-router';
import { type Schema, result } from '../api.ts';
import { useFormat } from '../shared/format.ts';
import { Button, Choice, Confirm, Done, Field, Problem, useAction } from '../shared/forms.tsx';
import { Title } from '../shared/Frame.tsx';
import type { Order } from '../shared/Orders.tsx';
import { useApi } from '../shared/session.tsx';
import { Row, Table } from '../shared/Table.tsx';
import { useProducts } from './Products.tsx';

const columns = 'order,customer,partner,model,until,site,product,quantity,countries';
const longestFile = 256 * 1024;
const models: Schema['LicenceModelKind'][] = ['perpetual', 'subscription', 'trial', 'demo', 'nfr', 'developer'];

/** The codes of new orders. The portal keeps no code, so this is the only time that anybody sees them (LPT-U-067). */
export function Codes({ orders }: { orders: readonly Order[] }) {
  const t = useT();
  const format = useFormat();
  const lines = orders.flatMap((order) => order.sites.map((site) => ({ order, site })));
  const save = () => {
    // An order's number starts with a letter or digit and has only these and . _ / - (spec LPT §5): no quotes, and never a formula.
    const text = ['order,site,code', ...lines.map(({ order, site }) => `${order.number},${site.number},${site.code}`)];
    const address = URL.createObjectURL(new Blob([`${text.join('\r\n')}\r\n`], { type: 'text/csv' }));
    const link = document.createElement('a');
    link.href = address;
    link.download = 'activation-codes.csv';
    link.click();
    URL.revokeObjectURL(address);
  };
  return (
    <>
      <Done>{t('codes.text')}</Done>
      <Table
        label={t('orders.codes')}
        columns={[t('orders.order'), t('sites.customer'), t('sites.site'), t('codes.code')]}
      >
        {lines.map(({ order, site }) => (
          <Row
            key={`${order.id} ${site.number}`}
            cells={[
              <Link key="order" to={`/orders/${order.id}`} className="underline">
                <bdi>{order.number}</bdi>
              </Link>,
              <bdi key="customer">{order.customerName}</bdi>,
              format.number(site.number),
              <span key="code" dir="ltr" className="font-mono whitespace-nowrap select-all">
                {site.code}
              </span>,
            ]}
          />
        ))}
      </Table>
      <div>
        <Button look="quiet" onClick={save}>
          {t('codes.save')}
        </Button>
      </div>
    </>
  );
}

/** Orders as the ERP writes them. All are taken or none, and the refusal names every line that is wrong. */
export function ImportOrders() {
  const t = useT();
  const api = useApi();
  const queries = useQueryClient();
  const [file, setFile] = useState<File>();
  const [orders, setOrders] = useState<Order[]>();
  const { busy, error, run } = useAction();
  const submit = (event: FormEvent) => {
    event.preventDefault();
    void run(async () => {
      setOrders(
        await result(
          api.client.POST('/api/v1/orders/import', {
            body: file as unknown as string,
            bodySerializer: (body) => body,
            headers: { 'Content-Type': 'text/csv' },
          }),
        ),
      );
      await queries.invalidateQueries({ queryKey: ['orders'] });
    });
  };
  return (
    <>
      <Title>{t('orderImport.title')}</Title>
      {orders !== undefined ? (
        <Codes orders={orders} />
      ) : (
        <form className="flex max-w-xl flex-col gap-4" onSubmit={submit}>
          <p>{t('orderImport.text')}</p>
          <p dir="ltr" className="font-mono text-sm break-all">
            {columns}
          </p>
          <Field
            label={t('orderImport.file')}
            type="file"
            accept=".csv,text/csv"
            required
            onChange={(event) => setFile(event.target.files?.[0])}
          />
          {error !== undefined && <Problem error={error} />}
          <div>
            <Button type="submit" disabled={busy || file === undefined || file.size > longestFile}>
              {t('orderImport.do')}
            </Button>
          </div>
        </form>
      )}
    </>
  );
}

interface Line {
  id: number;
  product: string;
  quantity: string;
  site: string;
}

export function NewOrder() {
  const t = useT();
  const api = useApi();
  const queries = useQueryClient();
  const products = useProducts();
  const names = useId();
  const [head, setHead] = useState({ number: '', customer: '', partner: '', until: '', countries: '' });
  const [model, setModel] = useState(models[0] ?? 'perpetual');
  const [lines, setLines] = useState<Line[]>([{ id: 0, product: '', quantity: '1', site: '1' }]);
  const [order, setOrder] = useState<Order>();
  const { busy, error, run } = useAction();
  const text = (name: keyof typeof head) => ({
    value: head[name],
    onChange: (event: { target: { value: string } }) => setHead({ ...head, [name]: event.target.value }),
  });
  const set = (id: number, change: Partial<Line>) =>
    setLines(lines.map((line) => (line.id === id ? { ...line, ...change } : line)));
  const submit = (event: FormEvent) => {
    event.preventDefault();
    void run(async () => {
      setOrder(
        await result(
          api.client.POST('/api/v1/orders', {
            body: {
              number: head.number.trim(),
              customer: head.customer.trim(),
              partner: head.partner.trim() === '' ? null : head.partner.trim(),
              model,
              until: head.until,
              countries: head.countries.trim() === '' ? null : head.countries.trim().toUpperCase(),
              lines: lines.map((line, index) => ({
                line: index + 1,
                product: line.product.trim(),
                quantity: Number(line.quantity),
                site: Number(line.site),
              })),
            },
          }),
        ),
      );
      await queries.invalidateQueries({ queryKey: ['orders'] });
    });
  };
  if (order !== undefined) {
    return (
      <>
        <Title>{t('orders.titleOf', { number: order.number })}</Title>
        <Codes orders={[order]} />
      </>
    );
  }
  return (
    <>
      <Title>{t('orderNew.title')}</Title>
      <form className="flex max-w-3xl flex-col gap-4" onSubmit={submit}>
        <p>{t('orderNew.text')}</p>
        <div className="grid gap-4 sm:grid-cols-2">
          <Field label={t('orders.number')} required maxLength={50} {...text('number')} />
          <OrganisationField label={t('orderNew.customer')} kind="customer" required {...text('customer')} />
          <OrganisationField label={t('orderNew.partner')} kind="partner" {...text('partner')} />
          <Choice
            label={t('licence.model')}
            value={model}
            onChange={(event) => setModel(event.target.value as (typeof models)[number])}
          >
            {models.map((one) => (
              <option key={one} value={one}>
                {t(`licence.models.${one}`)}
              </option>
            ))}
          </Choice>
          <Field
            label={t(model === 'perpetual' ? 'licence.supportUntil' : 'licence.until')}
            type="date"
            required
            {...text('until')}
          />
          <Field label={t('orderNew.countries')} hint={t('orderNew.countriesHint')} {...text('countries')} />
        </div>
        <datalist id={names}>
          {products.data
            ?.filter((product) => !product.disabled)
            .map((product) => (
              <option key={product.code} value={product.code}>
                {product.name}
              </option>
            ))}
        </datalist>
        {lines.map((line, index) => (
          <fieldset key={line.id} className="flex flex-wrap items-end gap-3 rounded-md border border-wp-border p-3">
            <legend className="px-1">{t('orderNew.line', { line: index + 1 })}</legend>
            <div className="grow">
              <Field
                label={t('products.code')}
                list={names}
                required
                value={line.product}
                onChange={(event) => set(line.id, { product: event.target.value })}
              />
            </div>
            <div className="w-28">
              <Field
                label={t('orderNew.quantity')}
                type="number"
                min={1}
                required
                value={line.quantity}
                onChange={(event) => set(line.id, { quantity: event.target.value })}
              />
            </div>
            <div className="w-24">
              <Field
                label={t('sites.site')}
                type="number"
                min={1}
                max={100}
                required
                value={line.site}
                onChange={(event) => set(line.id, { site: event.target.value })}
              />
            </div>
            {lines.length > 1 && (
              <Button look="quiet" onClick={() => setLines(lines.filter((other) => other.id !== line.id))}>
                {t('orderNew.remove', { line: index + 1 })}
              </Button>
            )}
          </fieldset>
        ))}
        <div>
          <Button
            look="quiet"
            onClick={() =>
              setLines([
                ...lines,
                {
                  id: Math.max(...lines.map((line) => line.id)) + 1,
                  product: '',
                  quantity: '1',
                  site: lines.at(-1)?.site ?? '1',
                },
              ])
            }
          >
            {t('orderNew.add')}
          </Button>
        </div>
        {error !== undefined && <Problem error={error} />}
        <div>
          <Button type="submit" disabled={busy}>
            {t('orderNew.do')}
          </Button>
        </div>
      </form>
    </>
  );
}

/** The company's number of an organisation; what is typed looks for the name too. */
export function OrganisationField({
  label,
  kind,
  value,
  ...field
}: {
  label: string;
  kind: 'customer' | 'partner';
  value: string;
  required?: boolean;
  onChange: (event: { target: { value: string } }) => void;
}) {
  const api = useApi();
  const list = useId();
  const search = value.trim();
  const found = useQuery({
    queryKey: ['organisations', 'field', kind, search],
    enabled: search !== '',
    queryFn: () => result(api.client.GET('/api/v1/organisations', { params: { query: { kind, search } } })),
  });
  return (
    <>
      <Field label={label} list={list} maxLength={100} autoComplete="off" value={value} {...field} />
      <datalist id={list}>
        {found.data?.map((organisation) => (
          <option key={organisation.id} value={organisation.reference}>
            {organisation.name}
          </option>
        ))}
      </datalist>
    </>
  );
}

/** Ends an order that was wrong. */
export function CancelOrder({ order }: { order: Order }) {
  const t = useT();
  const api = useApi();
  const queries = useQueryClient();
  const { busy, error, run } = useAction();
  if (order.cancelled) {
    return null;
  }
  return (
    <div className="flex flex-col items-start gap-3">
      {error !== undefined && <Problem error={error} />}
      <Confirm
        action={t('orderCancel.action')}
        text={t('orderCancel.text')}
        yes={t('orderCancel.yes')}
        disabled={busy}
        onYes={() =>
          void run(async () => {
            await result(api.client.POST('/api/v1/orders/{id}/cancel', { params: { path: { id: order.id } } }));
            await queries.invalidateQueries({ queryKey: ['orders'] });
          })
        }
      />
    </div>
  );
}

/** A new code for one site of an order in place of a lost one. */
export function ReplaceCode({ order, site }: { order: Order; site: Schema['OrderSiteView'] }) {
  const t = useT();
  const api = useApi();
  const queries = useQueryClient();
  const [code, setCode] = useState<string>();
  const { busy, error, run } = useAction();
  if (order.cancelled) {
    return null;
  }
  return (
    <div className="flex flex-col items-start gap-3">
      {error !== undefined && <Problem error={error} />}
      {code !== undefined && (
        <Done>
          {t('codes.one')}{' '}
          <span dir="ltr" className="font-mono whitespace-nowrap select-all">
            {code}
          </span>
        </Done>
      )}
      <Confirm
        action={t('codeReplace.action')}
        text={t('codeReplace.text')}
        yes={t('codeReplace.yes')}
        disabled={busy}
        onYes={() =>
          void run(async () => {
            const answer = await result(
              api.client.POST('/api/v1/orders/{id}/sites/{number}/code', {
                params: { path: { id: order.id, number: site.number } },
              }),
            );
            setCode(answer.code ?? undefined);
            await queries.invalidateQueries({ queryKey: ['orders'] });
          })
        }
      />
    </div>
  );
}
