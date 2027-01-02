import { useQuery, useQueryClient } from '@tanstack/react-query';
import { useT } from '@watchpoint/i18n';
import { type FormEvent, type ReactNode, useId, useState } from 'react';
import { Link, useParams } from 'react-router';
import { type Schema, result } from '../api.ts';
import { Badge } from '../shared/Badge.tsx';
import { useFormat } from '../shared/format.ts';
import { Button, Checkbox, Choice, Problem, TextArea, useAction } from '../shared/forms.tsx';
import { Loading, Title } from '../shared/Frame.tsx';
import { quotaNames } from '../shared/licence.ts';
import { Comments, RequestFacts, StatusBadge, useRequest } from '../shared/Requests.tsx';
import { may, useApi, useMe } from '../shared/session.tsx';
import { useSite } from '../shared/Sites.tsx';
import { Facts, Row, Table } from '../shared/Table.tsx';
import { Due } from './Queue.tsx';

type View = Schema['RequestView'];
type Team = Schema['TeamView'];
type Draft = Schema['DraftView'];
type Kind = NonNullable<Schema['LicenceType']>;

/** One request for the team that decides about it. */
export function ReviewPage() {
  const t = useT();
  const { id = '' } = useParams();
  const request = useRequest(id);
  if (request.data === undefined || request.data.team === null) {
    return (
      <>
        <Title>{t('requests.request')}</Title>
        {request.error !== null ? <Problem error={request.error} /> : <Loading />}
      </>
    );
  }
  return <Review view={request.data} team={request.data.team} />;
}

function Review({ view, team }: { view: View; team: Team }) {
  const t = useT();
  const api = useApi();
  const me = useMe();
  const queries = useQueryClient();
  const { busy, error, run } = useAction();
  const { id, status, kind, siteName } = view.request;
  const reviews = may(me, 'reviewRequests');

  /** Does one step of the review and shows what became of the request, its site and its licences. */
  const step = (change: () => Promise<unknown>) =>
    void run(async () => {
      await change();
      await Promise.all(
        ['requests', 'sites', 'licences', 'flags'].map((key) => queries.invalidateQueries({ queryKey: [key] })),
      );
    });
  const path = { params: { path: { id } } };
  return (
    <>
      <Title>{t('requests.titleOf', { kind: t(`requests.kinds.${kind}`), site: siteName })}</Title>
      <Facts
        facts={[
          [t('requests.state'), <StatusBadge key="status" status={status} />],
          [t('queue.assignedTo'), team.assignedTo && <bdi>{team.assignedTo}</bdi>],
          [t('review.firstApprovedBy'), team.firstApprovedBy && <bdi>{team.firstApprovedBy}</bdi>],
          [t('review.decidedBy'), team.decidedBy && <bdi>{team.decidedBy}</bdi>],
          [t('queue.dueAt'), view.request.work?.dueAt ? <Due at={view.request.work.dueAt} /> : null],
          [t('requests.message'), view.message && <Text>{view.message}</Text>],
        ]}
      />
      {error !== undefined && <Problem error={error} />}
      {reviews && (status === 'submitted' || status === 'inReview') && (
        <div>
          <Button
            look={status === 'submitted' ? 'main' : 'quiet'}
            disabled={busy}
            onClick={() =>
              step(() =>
                result(api.client.POST('/api/v1/requests/{id}/assign', { ...path, body: { revision: view.revision } })),
              )
            }
          >
            {t(status === 'submitted' ? 'review.take' : 'review.takeOver')}
          </Button>
        </div>
      )}
      <Checks checks={team.checks} />
      {status === 'inReview' && reviews ? (
        // Whatever somebody else changed meanwhile starts the form again.
        <Decision key={view.revision} view={view} team={team} busy={busy} step={step} />
      ) : (
        team.licence !== null && <LicenceOf view={view} draft={team.licence} />
      )}
      {status === 'approved' && may(me, 'issueLicences') && (
        <section aria-labelledby="signer" className="flex flex-col items-start gap-3">
          <h2 id="signer" className="font-semibold">
            {t('review.waitsForSigner')}
          </h2>
          <p>{t('review.waitsForSignerText')}</p>
          <Button
            disabled={busy}
            onClick={() => step(() => result(api.client.POST('/api/v1/requests/{id}/issue', path)))}
          >
            {t('review.issue')}
          </Button>
        </section>
      )}
      <RequestFacts view={view} />
      <Comments view={view} />
    </>
  );
}

const Text = ({ children }: { children: string }) => (
  <span className="break-words whitespace-pre-wrap" dir="auto">
    {children}
  </span>
);

/** What a reviewer should look at (LPT-U-061). The portal decides nothing by itself. */
function Checks({ checks }: { checks: Team['checks'] }) {
  const t = useT();
  const format = useFormat();
  if (checks.length === 0) {
    return <p>{t('checks.none')}</p>;
  }
  const values = (check: Schema['CheckView']): ReactNode => {
    switch (check.kind) {
      case 'usageAboveOrder':
        return check.values
          .map((value) => (quotaNames.some((name) => name === value) ? t(`licence.items.${value}`) : value))
          .join(', ');
      case 'hardwareElsewhere':
        return check.values.map((site) => (
          <Link key={site} to={`/sites/${encodeURIComponent(site)}`} className="me-2 font-mono break-all underline">
            {site}
          </Link>
        ));
      case 'countryNotInOrder':
        return check.values.map((country) => format.country(country)).join(', ');
      default:
        return check.values.join(', ');
    }
  };
  return (
    <section
      aria-labelledby="checks"
      className="rounded-md border border-wp-state-warning bg-wp-state-warning-bg p-3 text-wp-state-warning-fg"
    >
      <h2 id="checks" className="font-semibold">
        {t('checks.title')}
      </h2>
      <ul className="list-disc ps-6">
        {checks.map((check) => (
          <li key={check.kind}>
            {t(`checks.${check.kind}`)} <bdi>{values(check)}</bdi>
          </li>
        ))}
      </ul>
    </section>
  );
}

const longestMessage = 2000;
const kinds: Kind[] = ['hardwareBound', 'onlineValidated'];

/**
 * Chooses the lines of the orders, shows the licence that they give, and approves it, rejects the request or sends it back (LPT-U-062
 * to LPT-U-065). It starts with what somebody chose before, or with the parts that the site has already.
 */
function Decision({
  view,
  team,
  busy,
  step,
}: {
  view: View;
  team: Team;
  busy: boolean;
  step: (change: () => Promise<unknown>) => void;
}) {
  const t = useT();
  const api = useApi();
  const chosenBefore = team.lines.some((line) => line.chosen);
  const [lines, setLines] = useState<ReadonlySet<string>>(
    () => new Set(team.lines.filter((line) => (chosenBefore ? line.chosen : line.taken)).map((line) => line.id)),
  );
  const [type, setType] = useState<Kind>(team.type ?? 'hardwareBound');
  const [newKey, setNewKey] = useState(false);
  const [message, setMessage] = useState('');
  const otherKey = team.checks.some((check) => check.kind === 'otherKey');
  const path = { params: { path: { id: view.request.id } } };
  // In the order of the page, whatever was clicked first.
  const chosen = team.lines.filter((line) => lines.has(line.id)).map((line) => line.id);
  const draft = useQuery({
    queryKey: ['requests', view.request.id, 'draft', view.revision, type, chosen],
    enabled: chosen.length > 0,
    queryFn: () => result(api.client.POST('/api/v1/requests/{id}/draft', { ...path, body: { lines: chosen, type } })),
  });
  const approve = (event: FormEvent) => {
    event.preventDefault();
    step(() =>
      result(
        api.client.POST('/api/v1/requests/{id}/approve', {
          ...path,
          body: { revision: view.revision, lines: chosen, type, registerNewKey: newKey },
        }),
      ),
    );
  };
  const refuse = (correct: boolean) =>
    step(() => {
      const body = { ...path, body: { revision: view.revision, message: message.trim() } };
      return result(
        correct
          ? api.client.POST('/api/v1/requests/{id}/correction', body)
          : api.client.POST('/api/v1/requests/{id}/reject', body),
      );
    });
  return (
    <>
      {team.firstApprovedBy !== null && (
        <p role="status" className="rounded-md border border-wp-accent bg-wp-surface px-3 py-2">
          {t('review.secondPerson', { name: team.firstApprovedBy })}
        </p>
      )}
      <form onSubmit={approve} className="flex flex-col gap-4" aria-label={t('review.approve')}>
        <Lines lines={team.lines} chosen={lines} choose={setLines} />
        <div className="max-w-xs">
          <Choice label={t('review.type')} value={type} onChange={(event) => setType(event.target.value as Kind)}>
            {kinds.map((one) => (
              <option key={one} value={one}>
                {t(`review.types.${one}`)}
              </option>
            ))}
          </Choice>
        </div>
        {chosen.length === 0 ? (
          <p>{t('review.chooseLines')}</p>
        ) : draft.data !== undefined ? (
          <LicenceOf view={view} draft={draft.data} />
        ) : draft.error !== null ? (
          <Problem error={draft.error} />
        ) : (
          <Loading />
        )}
        {otherKey && <Checkbox label={t('review.newKey')} checked={newKey} onChange={setNewKey} />}
        <div>
          <Button type="submit" disabled={busy || draft.data === undefined || (otherKey && !newKey)}>
            {t('review.approve')}
          </Button>
        </div>
      </form>
      <section aria-labelledby="refuse" className="flex max-w-xl flex-col gap-3">
        <h2 id="refuse" className="font-semibold">
          {t('review.refuse')}
        </h2>
        <TextArea
          label={t('review.message')}
          rows={3}
          maxLength={longestMessage}
          value={message}
          onChange={(event) => setMessage(event.target.value)}
        />
        <div className="flex flex-wrap gap-3">
          <Button look="quiet" disabled={busy || message.trim() === ''} onClick={() => refuse(true)}>
            {t('review.correction')}
          </Button>
          <Button look="danger" disabled={busy || message.trim() === ''} onClick={() => refuse(false)}>
            {t('review.reject')}
          </Button>
        </div>
      </section>
    </>
  );
}

/** One site of one order: its lines belong together. */
const partOf = (line: Schema['LineView']) => `${line.orderNumber} ${line.site}`;

function Lines({
  lines,
  chosen,
  choose,
}: {
  lines: Team['lines'];
  chosen: ReadonlySet<string>;
  choose: (lines: ReadonlySet<string>) => void;
}) {
  const t = useT();
  const format = useFormat();
  const heading = useId();
  const parts = [...new Set(lines.map(partOf))].map((key) => lines.filter((line) => partOf(line) === key));
  return (
    <section aria-labelledby={heading} className="flex flex-col gap-3">
      <h2 id={heading} className="font-semibold">
        {t('review.lines')}
      </h2>
      {lines.length === 0 && <p>{t('review.noLines')}</p>}
      {parts.map((part) => (
        <fieldset key={part[0]?.id} className="rounded-md border border-wp-border p-3">
          <legend className="px-1">
            {t('review.part', { order: part[0]?.orderNumber ?? '', site: part[0]?.site ?? '' })}{' '}
            <Badge look="plain">{t(part[0]?.taken === true ? 'review.taken' : 'review.free')}</Badge>
          </legend>
          {part.map(({ id, item }) => (
            <Checkbox
              key={id}
              label={`${t(`licence.items.${item.kind}`)}: ${
                item.kind === 'edition'
                  ? t(`licence.editions.${item.value ?? ''}`)
                  : (item.value ?? format.number(item.quantity))
              }`}
              checked={chosen.has(id)}
              onChange={(on) => {
                const next = new Set(chosen);
                if (on) {
                  next.add(id);
                } else {
                  next.delete(id);
                }
                choose(next);
              }}
            />
          ))}
        </fieldset>
      ))}
    </section>
  );
}

/** What the site uses next to what it has and what it would get (LPT-U-060), and all that changes (LPT-U-062). */
function LicenceOf({ view, draft }: { view: View; draft: Draft }) {
  const t = useT();
  const format = useFormat();
  // While it is decided, the site still has the licence before; afterwards the difference alone tells what changed.
  const open = view.request.status === 'inReview';
  const now = useSite(view.request.installationId).data?.licence;
  const amount = (value: number | null | undefined) =>
    value === null || value === undefined ? t('licence.unlimited') : format.number(value);
  const until = draft.model.supportUntil ?? draft.model.termEnd ?? draft.model.expiresAt ?? '';
  const above = (
    <>
      {' '}
      <Badge look="bad">{t('review.tooLittle')}</Badge>
    </>
  );
  return (
    <section aria-labelledby="licence" className="flex flex-col gap-3">
      <h2 id="licence" className="font-semibold">
        {draft.licenceId === null
          ? t('review.firstLicence')
          : t('review.licence', { number: draft.licenceId, version: draft.version })}
      </h2>
      <Facts
        facts={[
          [t('licence.edition'), t(`licence.editions.${draft.edition}`)],
          [t('licence.model'), t(`licence.models.${draft.model.kind}`)],
          [t(draft.model.kind === 'perpetual' ? 'licence.supportUntil' : 'licence.until'), format.day(until)],
          [t('review.type'), draft.type && t(`review.types.${draft.type}`)],
          [t('orders.countries'), draft.countries?.map((country) => format.country(country)).join(', ')],
          [t('review.replaces'), draft.replaces.join(', ') || undefined],
        ]}
      />
      <Table
        label={t('review.comparison')}
        columns={[
          t('review.what'),
          t('review.uses'),
          ...(open && now ? [t('review.has')] : []),
          t(open ? 'review.gets' : 'review.licensed'),
        ]}
      >
        {quotaNames.map((name) => {
          const quota = draft.quotas[name];
          return (
            <Row
              key={name}
              cells={[
                t(`licence.items.${name}`),
                view.usage[name] == null ? t('requests.notKnown') : format.number(view.usage[name]),
                ...(open && now ? [amount(now.quotas[name])] : []),
                <span key="gets">
                  {amount(quota)}
                  {quota !== null && quota !== undefined && (view.usage[name] ?? 0) > quota && above}
                </span>,
              ]}
            />
          );
        })}
        <Row
          cells={[
            t('review.features'),
            <bdi key="uses">
              {view.usage.features == null ? t('requests.notKnown') : view.usage.features.join(', ') || '–'}
            </bdi>,
            ...(open && now ? [''] : []),
            <span key="gets">
              <bdi>{draft.features.join(', ') || '–'}</bdi>
              {view.usage.features?.some((feature) => !draft.features.includes(feature)) && above}
            </span>,
          ]}
        />
      </Table>
      {draft.currentLicenceId !== null &&
        (draft.differences.length === 0 ? (
          <p>{t('review.same')}</p>
        ) : (
          <Table label={t('review.changes')} columns={[t('review.changes'), t('review.before'), t('review.after')]}>
            {draft.differences.map((difference) => (
              <Row
                key={`${difference.what} ${difference.from ?? ''} ${difference.to ?? ''}`}
                cells={[
                  t(`review.fields.${difference.what}`),
                  <Value key="from" what={difference.what} value={difference.from} />,
                  <Value key="to" what={difference.what} value={difference.to} />,
                ]}
              />
            ))}
          </Table>
        ))}
    </section>
  );
}

/** One side of a difference: the portal names it as the licence file does. */
function Value({ what, value }: { what: string; value: string | null }) {
  const t = useT();
  const format = useFormat();
  if (value === null) {
    return '–';
  }
  switch (what) {
    case 'edition':
      return t(`licence.editions.${value}`);
    case 'model':
      return t(`licence.models.${value}`);
    case 'type':
      return t(`review.types.${value}`);
    case 'until':
      return format.day(value);
    case 'countries':
      return value
        .split(' ')
        .map((country) => format.country(country))
        .join(', ');
    case 'hardware':
      return value.includes('/') ? t('review.sameHardware', { of: value }) : <bdi>{value}</bdi>;
    default:
      return quotaNames.some((name) => name === what) ? format.number(Number(value)) : <bdi>{value}</bdi>;
  }
}
