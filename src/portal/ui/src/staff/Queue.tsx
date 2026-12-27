import { useT } from '@watchpoint/i18n';
import { Link, useSearchParams } from 'react-router';
import { type Schema, result } from '../api.ts';
import { Badge } from '../shared/Badge.tsx';
import { useFormat } from '../shared/format.ts';
import { Choice, Problem } from '../shared/forms.tsx';
import { Loading, Title } from '../shared/Frame.tsx';
import { StatusBadge } from '../shared/Requests.tsx';
import { useApi } from '../shared/session.tsx';
import { More, Row, Table, usePages } from '../shared/Table.tsx';

const statuses: Schema['RequestStatus'][] = [
  'submitted',
  'inReview',
  'approved',
  'issued',
  'rejected',
  'needsCorrection',
];
const filters = ['open', 'mine', 'all', ...statuses] as const;
type Filter = (typeof filters)[number];

const query = (filter: Filter) =>
  filter === 'all' ? {} : filter === 'open' ? { open: true } : filter === 'mine' ? { mine: true } : { status: filter };

/** The requests in the order of the work: the oldest first (LPT-U-059). The address keeps the filter. */
export function Queue() {
  const t = useT();
  const api = useApi();
  const format = useFormat();
  const [search, setSearch] = useSearchParams();
  const filter = filters.find((one) => one === search.get('show')) ?? 'open';
  const requests = usePages(
    ['requests', 'queue', filter],
    (after: string | undefined) =>
      result(api.client.GET('/api/v1/requests', { params: { query: { ...query(filter), ...(after && { after }) } } })),
    (last) => last.id,
  );
  const lines = requests.data?.pages.flat() ?? [];
  return (
    <>
      <Title>{t('queue.title')}</Title>
      <div className="max-w-xs">
        <Choice
          label={t('queue.show')}
          value={filter}
          onChange={(event) => setSearch({ show: event.target.value }, { replace: true })}
        >
          {filters.map((one) => (
            <option key={one} value={one}>
              {one === 'open' || one === 'mine' || one === 'all'
                ? t(`queue.filter.${one}`)
                : t(`requests.status.${one}`)}
            </option>
          ))}
        </Choice>
      </div>
      {requests.error !== null && <Problem error={requests.error} />}
      {requests.isPending ? (
        <Loading />
      ) : lines.length === 0 ? (
        requests.error === null && <p>{t('requests.none')}</p>
      ) : (
        <Table
          label={t('queue.title')}
          columns={[
            t('requests.receivedAt'),
            t('sites.site'),
            t('sites.customer'),
            t('requests.kind'),
            t('requests.state'),
            t('queue.assignedTo'),
            t('queue.dueAt'),
          ]}
        >
          {lines.map((request) => (
            <Row
              key={request.id}
              cells={[
                <Link key="open" to={`/requests/${request.id}`} className="underline">
                  {format.time(request.receivedAt)}
                </Link>,
                <bdi key="site">{request.siteName}</bdi>,
                <bdi key="customer">{request.customerName}</bdi>,
                t(`requests.kinds.${request.kind}`),
                <span key="status" className="flex flex-wrap gap-1">
                  <StatusBadge status={request.status} />
                  {request.status === 'inReview' && request.work?.firstApproval === true && (
                    <Badge look="look">{t('queue.secondPerson')}</Badge>
                  )}
                </span>,
                request.work?.assignedTo ? <bdi key="who">{request.work.assignedTo}</bdi> : '–',
                <Due key="due" at={request.work?.dueAt ?? null} />,
              ]}
            />
          ))}
        </Table>
      )}
      <More pages={requests} />
    </>
  );
}

const isLate = (at: string, now = Date.now()) => Date.parse(at) < now;

/** Until when a request should be decided. Late ones have the word for it too, not only the colour. */
export function Due({ at }: { at: string | null }) {
  const t = useT();
  const format = useFormat();
  if (at === null) {
    return '–';
  }
  return (
    <span className="flex flex-wrap items-center gap-1">
      {format.time(at)} {isLate(at) && <Badge look="bad">{t('queue.late')}</Badge>}
    </span>
  );
}
