import { useQuery } from '@tanstack/react-query';
import { useT } from '@watchpoint/i18n';
import type { ReactNode } from 'react';
import { Link, useParams } from 'react-router';
import { type Schema, result } from '../api.ts';
import { Badge, type Look } from './Badge.tsx';
import { useFormat } from './format.ts';
import { Problem } from './forms.tsx';
import { Loading, Title } from './Frame.tsx';
import { type LicenceState, licenceState, quotaNames } from './licence.ts';
import { PushCode } from './PushCode.tsx';
import { RequestTable } from './Requests.tsx';
import { manyCustomers, may, useApi, useMe } from './session.tsx';
import { Facts, More, Row, Table, usePages } from './Table.tsx';

type Site = Schema['InstallationView'];

const looks: Record<LicenceState, Look> = {
  valid: 'good',
  ends: 'look',
  supportEnds: 'look',
  supportOver: 'look',
  over: 'bad',
  revoked: 'bad',
};

function LicenceBadge({ site }: { site: Site }) {
  const t = useT();
  if (site.licence === null || site.licence === undefined) {
    return <Badge look="plain">{t('licence.state.none')}</Badge>;
  }
  const state = licenceState(site.licence);
  return <Badge look={looks[state]}>{t(`licence.state.${state}`)}</Badge>;
}

/** The sites that a person sees, with what their licence is worth (LPT-U-051). */
export function Sites({ children }: { children?: ReactNode }) {
  const t = useT();
  const api = useApi();
  const format = useFormat();
  const customers = manyCustomers(useMe());
  const sites = usePages(
    ['sites'],
    (after: string | undefined) =>
      result(api.client.GET('/api/v1/installations', { params: { query: after === undefined ? {} : { after } } })),
    (last) => last.id,
  );
  const lines = (sites.data?.pages.flat() ?? []).toSorted(
    (a, b) => a.customerName.localeCompare(b.customerName) || a.name.localeCompare(b.name),
  );
  return (
    <>
      <Title>{t('sites.title')}</Title>
      {children}
      {sites.error !== null && <Problem error={sites.error} />}
      {sites.isPending ? (
        <Loading />
      ) : lines.length === 0 ? (
        sites.error === null && <p>{t('sites.none')}</p>
      ) : (
        <Table
          label={t('sites.title')}
          columns={[
            t('sites.name'),
            ...(customers ? [t('sites.customer')] : []),
            t('licence.title'),
            t('licence.until'),
            t('sites.lastCheckIn'),
          ]}
        >
          {lines.map((site) => (
            <Row
              key={site.id}
              cells={[
                <Link key="name" to={`/sites/${encodeURIComponent(site.id)}`} className="underline">
                  <bdi>{site.name}</bdi>
                </Link>,
                ...(customers ? [<bdi key="customer">{site.customerName}</bdi>] : []),
                <LicenceBadge key="state" site={site} />,
                site.licence ? format.day(site.licence.until) : '–',
                site.lastCheckInAt === null ? t('sites.never') : format.time(site.lastCheckInAt),
              ]}
            />
          ))}
        </Table>
      )}
      <More pages={sites} />
    </>
  );
}

export function useSite(id: string) {
  const api = useApi();
  return useQuery({
    queryKey: ['sites', id],
    queryFn: () => result(api.client.GET('/api/v1/installations/{id}', { params: { path: { id } } })),
  });
}

/** One site: its licence, all licences it had with their files, and its requests (LPT-U-052, LPT-U-053). The staff has `more` of it. */
export function SitePage({ more }: { more?: (site: Site) => ReactNode }) {
  const t = useT();
  const { id = '' } = useParams();
  const site = useSite(id);
  if (site.data === undefined) {
    return (
      <>
        <Title>{t('sites.site')}</Title>
        {site.error !== null ? <Problem error={site.error} /> : <Loading />}
      </>
    );
  }
  return <SiteDetails site={site.data} more={more?.(site.data)} />;
}

function SiteDetails({ site, more }: { site: Site; more: ReactNode }) {
  const t = useT();
  const me = useMe();
  const format = useFormat();
  const { licence } = site;
  return (
    <>
      <Title>{site.name}</Title>
      {site.duplicate && (
        <p
          role="alert"
          className="rounded-md border border-wp-state-warning bg-wp-state-warning-bg px-3 py-2 text-wp-state-warning-fg"
        >
          {t('sites.duplicate')}
        </p>
      )}
      <Facts
        facts={[
          [t('sites.customer'), manyCustomers(me) ? <bdi>{site.customerName}</bdi> : null],
          [t('sites.country'), site.country === null ? null : format.country(site.country)],
          [
            t('sites.installation'),
            <span key="id" dir="ltr" className="font-mono break-all">
              {site.id}
            </span>,
          ],
          [t('sites.lastCheckIn'), site.lastCheckInAt === null ? t('sites.never') : format.time(site.lastCheckInAt)],
        ]}
      />
      <section className="flex flex-col gap-3" aria-labelledby="licence">
        <h2 id="licence" className="flex flex-wrap items-center gap-3 font-semibold">
          {t('licence.title')} <LicenceBadge site={site} />
        </h2>
        {licence ? (
          <Facts
            facts={[
              [t('licence.edition'), t(`licence.editions.${licence.edition}`)],
              [t('licence.model'), t(`licence.models.${licence.model}`)],
              [t(licence.model === 'perpetual' ? 'licence.supportUntil' : 'licence.until'), format.day(licence.until)],
              ...quotaNames.map(
                (name) =>
                  [
                    t(`licence.items.${name}`),
                    licence.quotas[name] === null || licence.quotas[name] === undefined
                      ? t('licence.unlimited')
                      : format.number(licence.quotas[name]),
                  ] as const,
              ),
            ]}
          />
        ) : (
          <p>{t('licence.none')}</p>
        )}
      </section>
      {more}
      {site.pushCode && may(me, 'readLicences') && <PushCode site={site} />}
      {may(me, 'readLicences') && <History site={site} />}
      {may(me, 'readRequests') && (
        <section className="flex flex-col gap-3" aria-labelledby="requests">
          <h2 id="requests" className="font-semibold">
            {t('requests.title')}
          </h2>
          <RequestTable installation={site.id} />
        </section>
      )}
    </>
  );
}

/** Every licence of a site, the newest first. A file is there as long as nobody took the licence back. */
function History({ site }: { site: Site }) {
  const t = useT();
  const api = useApi();
  const format = useFormat();
  const licences = usePages(
    ['licences', site.id],
    (from: { after: string; version: number } | undefined) =>
      result(api.client.GET('/api/v1/licences', { params: { query: { installation: site.id, ...from } } })),
    (last) => ({ after: last.licenceId, version: last.version }),
  );
  const lines = licences.data?.pages.flat() ?? [];
  return (
    <section className="flex flex-col gap-3" aria-labelledby="history">
      <h2 id="history" className="font-semibold">
        {t('licence.history')}
      </h2>
      {licences.error !== null && <Problem error={licences.error} />}
      {licences.isPending ? (
        <Loading />
      ) : (
        lines.length > 0 && (
          <Table
            label={t('licence.history')}
            columns={[t('licence.number'), t('licence.version'), t('licence.issuedAt'), t('licence.file')]}
          >
            {lines.map((line) => (
              <Row
                key={`${line.licenceId} ${line.version}`}
                cells={[
                  <span key="number" dir="ltr">
                    {line.licenceId}
                  </span>,
                  format.number(line.version),
                  format.time(line.issuedAt),
                  line.revokedAt === null ? (
                    <a
                      key="file"
                      href={`/api/v1/licences/${encodeURIComponent(line.licenceId)}/${line.version}/file`}
                      download
                      className="underline"
                      aria-label={t('licence.downloadVersion', { version: line.version })}
                    >
                      {t('licence.download')}
                    </a>
                  ) : (
                    t('licence.revokedAt', { day: format.time(line.revokedAt) })
                  ),
                ]}
              />
            ))}
          </Table>
        )
      )}
      <More pages={licences} />
    </section>
  );
}
