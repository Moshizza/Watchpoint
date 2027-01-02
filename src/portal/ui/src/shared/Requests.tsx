import { useQuery, useQueryClient } from '@tanstack/react-query';
import { useT } from '@watchpoint/i18n';
import { type FormEvent, type ReactNode, useState } from 'react';
import { Link, useLocation, useParams } from 'react-router';
import { type Schema, result } from '../api.ts';
import { Badge, type Look } from './Badge.tsx';
import { useFormat } from './format.ts';
import { Button, Checkbox, Done, Problem, TextArea, useAction } from './forms.tsx';
import { Loading, Title } from './Frame.tsx';
import { quotaNames } from './licence.ts';
import { manyCustomers, may, useApi, useMe } from './session.tsx';
import { Facts, More, Row, Table, usePages } from './Table.tsx';

type Status = Schema['RequestStatus'];

const looks: Record<Status, Look> = {
  submitted: 'plain',
  inReview: 'plain',
  approved: 'plain',
  issued: 'good',
  rejected: 'bad',
  needsCorrection: 'look',
};

export function StatusBadge({ status }: { status: Status }) {
  const t = useT();
  return <Badge look={looks[status]}>{t(`requests.status.${status}`)}</Badge>;
}

/** The requests that a person sees, the newest first; of one site when `installation` says which. */
export function RequestTable({ installation }: { installation?: string }) {
  const t = useT();
  const api = useApi();
  const format = useFormat();
  const me = useMe();
  const site = installation === undefined;
  const customers = site && manyCustomers(me);
  const requests = usePages(
    ['requests', 'list', installation ?? ''],
    (after: string | undefined) =>
      result(
        api.client.GET('/api/v1/requests', {
          params: {
            query: { newest: true, ...(installation === undefined ? {} : { installation }), ...(after && { after }) },
          },
        }),
      ),
    (last) => last.id,
  );
  const lines = requests.data?.pages.flat() ?? [];
  return (
    <>
      {requests.error !== null && <Problem error={requests.error} />}
      {requests.isPending ? (
        <Loading />
      ) : lines.length === 0 ? (
        requests.error === null && <p>{t('requests.none')}</p>
      ) : (
        <Table
          label={t('requests.title')}
          columns={[
            t('requests.receivedAt'),
            t('requests.kind'),
            ...(site ? [t('sites.site')] : []),
            ...(customers ? [t('sites.customer')] : []),
            t('requests.state'),
          ]}
        >
          {lines.map((request) => (
            <Row
              key={request.id}
              cells={[
                <Link key="open" to={`/requests/${request.id}`} className="underline">
                  {format.time(request.receivedAt)}
                </Link>,
                t(`requests.kinds.${request.kind}`),
                ...(site ? [<bdi key="site">{request.siteName}</bdi>] : []),
                ...(customers ? [<bdi key="customer">{request.customerName}</bdi>] : []),
                <StatusBadge key="status" status={request.status} />,
              ]}
            />
          ))}
        </Table>
      )}
      <More pages={requests} />
    </>
  );
}

export function Requests({ children }: { children?: ReactNode }) {
  const t = useT();
  return (
    <>
      <Title>{t('requests.title')}</Title>
      {children}
      <RequestTable />
    </>
  );
}

export function useRequest(id: string) {
  const api = useApi();
  return useQuery({
    queryKey: ['requests', id],
    queryFn: () => result(api.client.GET('/api/v1/requests/{id}/review', { params: { path: { id } } })),
  });
}

/** One request for whoever sent it: where it stands, what the team says, and the thread (LPT-U-055, LPT-U-056). */
export function RequestPage() {
  const t = useT();
  const { id = '' } = useParams();
  const uploaded = (useLocation().state as { uploaded?: boolean } | null)?.uploaded === true;
  const request = useRequest(id);
  if (request.data === undefined) {
    return (
      <>
        <Title>{t('requests.request')}</Title>
        {request.error !== null ? <Problem error={request.error} /> : <Loading />}
      </>
    );
  }
  const { status, kind, siteName } = request.data.request;
  return (
    <>
      <Title>{t('requests.titleOf', { kind: t(`requests.kinds.${kind}`), site: siteName })}</Title>
      {uploaded && <Done>{t('requests.uploaded')}</Done>}
      <p className="flex flex-wrap items-center gap-3">
        <StatusBadge status={status} /> {t(`requests.next.${status}`)}
      </p>
      {request.data.message !== null && (
        <section aria-labelledby="message" className="flex flex-col gap-1 border-s-4 border-wp-accent ps-3">
          <h2 id="message" className="font-semibold">
            {t('requests.message')}
          </h2>
          <p className="break-words whitespace-pre-wrap" dir="auto">
            {request.data.message}
          </p>
        </section>
      )}
      <RequestFacts view={request.data} />
      <Comments view={request.data} />
    </>
  );
}

/** What the site wrote into its request. */
export function RequestFacts({ view }: { view: Schema['RequestView'] }) {
  const t = useT();
  const me = useMe();
  const format = useFormat();
  const { request, site, usage } = view;
  // A site that did not know a number yet leaves it out.
  const amount = (used: number | null | undefined) => (used == null ? t('requests.notKnown') : format.number(used));
  return (
    <section aria-labelledby="facts" className="flex flex-col gap-3">
      <h2 id="facts" className="font-semibold">
        {t('requests.facts')}
      </h2>
      <Facts
        facts={[
          [
            t('sites.site'),
            <Link key="site" to={`/sites/${encodeURIComponent(request.installationId)}`} className="underline">
              <bdi>{site.name}</bdi>
            </Link>,
          ],
          [t('sites.customer'), manyCustomers(me) ? <bdi>{request.customerName}</bdi> : null],
          [t('sites.country'), site.country === null ? null : format.country(site.country)],
          [t('requests.receivedAt'), format.time(request.receivedAt)],
          [
            t('requests.way'),
            t(view.byTeam ? 'requests.byTeam' : view.uploaded ? 'requests.byPerson' : 'requests.bySite'),
          ],
          [t('requests.code'), view.byTeam ? null : t(view.hasCode ? 'requests.withCode' : 'requests.withoutCode')],
          [t('requests.productVersion'), <bdi key="version">{view.watchpointVersion}</bdi>],
          [t('requests.nodes'), <bdi key="nodes">{view.nodes.join(', ')}</bdi>],
          ...quotaNames.map((name) => [t(`licence.items.${name}`), amount(usage[name])] as const),
          [
            t('requests.text'),
            view.text === null ? null : (
              <span key="text" className="break-words whitespace-pre-wrap" dir="auto">
                {view.text}
              </span>
            ),
          ],
        ]}
      />
    </section>
  );
}

const longestComment = 2000;

/** The thread of a request; the team chooses for each comment who may read it. */
export function Comments({ view }: { view: Schema['RequestView'] }) {
  const t = useT();
  const api = useApi();
  const me = useMe();
  const format = useFormat();
  const queries = useQueryClient();
  const [text, setText] = useState('');
  const team = may(me, 'reviewRequests');
  // A note stays inside unless somebody of the team decides otherwise.
  const [internal, setInternal] = useState(team);
  const { busy, error, run } = useAction();
  const submit = (event: FormEvent) => {
    event.preventDefault();
    void run(async () => {
      await result(
        api.client.POST('/api/v1/requests/{id}/comments', {
          params: { path: { id: view.request.id } },
          body: { text: text.trim(), internal },
        }),
      );
      setText('');
      await queries.invalidateQueries({ queryKey: ['requests', view.request.id] });
    });
  };
  return (
    <section aria-labelledby="comments" className="flex flex-col gap-3">
      <h2 id="comments" className="font-semibold">
        {t('comments.title')}
      </h2>
      {view.comments.length === 0 && <p>{t('comments.none')}</p>}
      <ol className="flex flex-col gap-3">
        {view.comments.map((comment, index) => (
          <li key={index} className="rounded-md border border-wp-border bg-wp-surface p-3">
            <p className="text-sm text-wp-text-muted">
              <bdi>{comment.author ?? t('comments.team')}</bdi> · {format.time(comment.at)}{' '}
              {comment.internal && <Badge look="look">{t('comments.note')}</Badge>}
            </p>
            <p className="break-words whitespace-pre-wrap" dir="auto">
              {comment.text}
            </p>
          </li>
        ))}
      </ol>
      {(may(me, 'createRequests') || team) && (
        <form className="flex max-w-xl flex-col gap-3" onSubmit={submit}>
          <TextArea
            label={t('comments.new')}
            required
            maxLength={longestComment}
            rows={3}
            value={text}
            onChange={(event) => setText(event.target.value)}
          />
          {team && <Checkbox label={t('comments.internal')} checked={internal} onChange={setInternal} />}
          {error !== undefined && <Problem error={error} />}
          <Button type="submit" disabled={busy || text.trim() === ''}>
            {t('comments.send')}
          </Button>
        </form>
      )}
    </section>
  );
}
