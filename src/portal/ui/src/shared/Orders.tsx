import { useQuery } from '@tanstack/react-query';
import { useT } from '@watchpoint/i18n';
import { type ReactNode, useState } from 'react';
import { Link, useParams } from 'react-router';
import { type Schema, result } from '../api.ts';
import { Badge } from './Badge.tsx';
import { useFormat } from './format.ts';
import { Problem, Search } from './forms.tsx';
import { Loading, Title } from './Frame.tsx';
import { useApi } from './session.tsx';
import { Facts, More, Row, Table, usePages } from './Table.tsx';

export type Order = Schema['OrderView'];

/** How far the codes of an order are used, or that it is over. */
export function OrderBadge({ order }: { order: Order }) {
  const t = useT();
  const used = order.sites.filter((site) => site.used).length;
  return order.cancelled ? (
    <Badge look="bad">{t('orders.cancelled')}</Badge>
  ) : (
    <Badge look={used === order.sites.length ? 'good' : 'plain'}>
      {t('orders.used', { used, sites: order.sites.length })}
    </Badge>
  );
}

/** The orders that a person sees, the newest first: a partner those it placed (LPT-U-057). */
export function Orders({ children }: { children?: ReactNode }) {
  const t = useT();
  const api = useApi();
  const format = useFormat();
  const [search, setSearch] = useState('');
  const orders = usePages(
    ['orders', 'list', search],
    (after: string | undefined) =>
      result(
        api.client.GET('/api/v1/orders', { params: { query: { ...(search && { search }), ...(after && { after }) } } }),
      ),
    (last) => last.id,
  );
  const lines = orders.data?.pages.flat() ?? [];
  return (
    <>
      <Title>{t('orders.title')}</Title>
      {children}
      <Search label={t('orders.search')} search={setSearch} />
      {orders.error !== null && <Problem error={orders.error} />}
      {orders.isPending ? (
        <Loading />
      ) : lines.length === 0 ? (
        orders.error === null && <p>{t('orders.none')}</p>
      ) : (
        <Table
          label={t('orders.title')}
          columns={[
            t('orders.number'),
            t('sites.customer'),
            t('licence.model'),
            t('orders.createdAt'),
            t('orders.codes'),
          ]}
        >
          {lines.map((order) => (
            <Row
              key={order.id}
              cells={[
                <Link key="number" to={`/orders/${order.id}`} className="underline">
                  <bdi>{order.number}</bdi>
                </Link>,
                <bdi key="customer">{order.customerName}</bdi>,
                t(`licence.models.${order.model}`),
                format.time(order.createdAt),
                <OrderBadge key="state" order={order} />,
              ]}
            />
          ))}
        </Table>
      )}
      <More pages={orders} />
    </>
  );
}

function useOrder(id: string) {
  const api = useApi();
  return useQuery({
    queryKey: ['orders', id],
    queryFn: () => result(api.client.GET('/api/v1/orders/{id}', { params: { path: { id } } })),
  });
}

/** One order; the staff has `more` of it, and of each of its sites. */
export function OrderPage({
  more,
  moreOfSite,
}: {
  more?: (order: Order) => ReactNode;
  moreOfSite?: (order: Order, site: Schema['OrderSiteView']) => ReactNode;
}) {
  const t = useT();
  const { id = '' } = useParams();
  const order = useOrder(id);
  if (order.data === undefined) {
    return (
      <>
        <Title>{t('orders.order')}</Title>
        {order.error !== null ? <Problem error={order.error} /> : <Loading />}
      </>
    );
  }
  return (
    <>
      <Title>{t('orders.titleOf', { number: order.data.number })}</Title>
      <OrderFacts order={order.data} />
      {order.data.sites.map((site) => (
        <OrderSite key={site.number} site={site}>
          {moreOfSite?.(order.data, site)}
        </OrderSite>
      ))}
      {more?.(order.data)}
    </>
  );
}

function OrderFacts({ order }: { order: Order }) {
  const t = useT();
  const format = useFormat();
  return (
    <Facts
      facts={[
        [t('orders.codes'), <OrderBadge key="state" order={order} />],
        [t('sites.customer'), <bdi key="customer">{order.customerName}</bdi>],
        [t('orders.partner'), order.partnerName === null ? null : <bdi key="partner">{order.partnerName}</bdi>],
        [t('licence.model'), t(`licence.models.${order.model}`)],
        [t(order.model === 'perpetual' ? 'licence.supportUntil' : 'licence.until'), format.day(order.until)],
        [t('orders.createdAt'), format.time(order.createdAt)],
        [t('orders.countries'), order.countries.map((country) => format.country(country)).join(', ')],
      ]}
    />
  );
}

/** The part of an order for one site. A code was shown once, to whoever entered the order: here is only its end. */
function OrderSite({ site, children }: { site: Schema['OrderSiteView']; children?: ReactNode }) {
  const t = useT();
  const format = useFormat();
  const heading = `order-site-${site.number}`;
  return (
    <section aria-labelledby={heading} className="flex flex-col gap-2 rounded-md border border-wp-border p-3">
      <h2 id={heading} className="flex flex-wrap items-center gap-3 font-semibold">
        {t('orders.site', { number: site.number })}
        <Badge look={site.used ? 'good' : 'plain'}>{t(site.used ? 'orders.codeUsed' : 'orders.codeOpen')}</Badge>
      </h2>
      <p>
        {t('orders.codeEnds')} <bdi className="font-mono">{site.codeEnding}</bdi>
      </p>
      {site.installationId && (
        <Link to={`/sites/${encodeURIComponent(site.installationId)}`} className="self-start underline">
          {t('orders.toSite')}
        </Link>
      )}
      <ul className="list-disc ps-6">
        {site.items.map((item) => (
          <li key={item.line}>
            {t(`licence.items.${item.kind}`)}:{' '}
            {item.kind === 'edition' ? (
              t(`licence.editions.${item.value ?? ''}`)
            ) : item.value !== null ? (
              <bdi className="font-mono">{item.value}</bdi>
            ) : (
              format.number(item.quantity)
            )}
          </li>
        ))}
      </ul>
      {children}
    </section>
  );
}
