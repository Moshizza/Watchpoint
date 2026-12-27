import { useQuery } from '@tanstack/react-query';
import { useT } from '@watchpoint/i18n';
import { useState } from 'react';
import { Link } from 'react-router';
import { type Schema, result } from '../api.ts';
import { Choice, Problem } from '../shared/forms.tsx';
import { useFormat } from '../shared/format.ts';
import { Loading, Title } from '../shared/Frame.tsx';
import { useApi } from '../shared/session.tsx';
import { More, Row, Table, usePages } from '../shared/Table.tsx';

const steps = ['7', '30', '90'] as const;

/** The figures for the staff: what ends soon, what is in use, and how fast requests are decided (LPT-U-132). */
export function Reports() {
  const t = useT();
  const api = useApi();
  const report = useQuery({ queryKey: ['reports'], queryFn: () => result(api.client.GET('/api/v1/reports')) });
  return (
    <>
      <Title>{t('reports.title')}</Title>
      <Renewals counts={report.data?.renewals ?? []} />
      {report.data !== undefined ? (
        <Figures report={report.data} />
      ) : report.error !== null ? (
        <Problem error={report.error} />
      ) : (
        <Loading />
      )}
    </>
  );
}

function Renewals({ counts }: { counts: Schema['RenewalCount'][] }) {
  const t = useT();
  const api = useApi();
  const format = useFormat();
  const [days, setDays] = useState<string>('30');
  const renewals = usePages(
    ['reports', 'renewals', days],
    (after: string | undefined) =>
      result(
        api.client.GET('/api/v1/reports/renewals', {
          params: { query: { days: Number(days), ...(after === undefined ? {} : { after }) } },
        }),
      ),
    (last) => last.installationId,
  );
  const lines = renewals.data?.pages.flat() ?? [];
  return (
    <section className="flex flex-col gap-3">
      <h2 className="font-semibold">{t('reports.renewals')}</h2>
      <Choice label={t('reports.within')} value={days} onChange={(event) => setDays(event.target.value)}>
        {steps.map((step) => {
          const sites = counts.find((count) => count.days === Number(step))?.sites;
          return (
            <option key={step} value={step}>
              {sites === undefined
                ? t('reports.days', { days: step })
                : t('reports.daysWith', { days: step, sites: format.number(sites) })}
            </option>
          );
        })}
      </Choice>
      {renewals.error !== null && <Problem error={renewals.error} />}
      {renewals.isPending ? (
        <Loading />
      ) : lines.length === 0 ? (
        renewals.error === null && <p>{t('reports.noRenewals')}</p>
      ) : (
        <Table
          label={t('reports.renewals')}
          columns={[
            t('sites.site'),
            t('sites.customer'),
            t('licence.edition'),
            t('licence.model'),
            t('reports.ends'),
            t('reports.request'),
          ]}
        >
          {lines.map((line) => (
            <Row
              key={line.installationId}
              cells={[
                <Link key="site" to={`/sites/${encodeURIComponent(line.installationId)}`} className="underline">
                  <bdi>{line.siteName}</bdi>
                </Link>,
                <bdi key="customer">{line.customerName}</bdi>,
                t(`licence.editions.${line.edition}`),
                t(`licence.models.${line.model}`),
                format.day(line.until),
                line.waiting ? t('reports.waiting') : '–',
              ]}
            />
          ))}
        </Table>
      )}
      <More pages={renewals} />
    </section>
  );
}

function Figures({ report }: { report: Schema['ReportView'] }) {
  const t = useT();
  const format = useFormat();
  return (
    <>
      <section className="flex flex-col gap-3">
        <h2 className="font-semibold">{t('reports.inUse')}</h2>
        <p>{t('reports.sites', { count: format.number(report.sites) })}</p>
        <div className="grid gap-4 md:grid-cols-3">
          <Shares
            label={t('licence.edition')}
            shares={report.editions}
            name={(edition) => t(`licence.editions.${edition}`)}
          />
          <Shares label={t('requests.productVersion')} shares={report.versions} name={(version) => version} />
          <Shares label={t('sites.country')} shares={report.countries} name={format.country} />
        </div>
      </section>
      <section className="flex flex-col gap-3">
        <h2 className="font-semibold">{t('reports.months')}</h2>
        <p>{t('reports.monthsText')}</p>
        <Table
          label={t('reports.months')}
          columns={[
            t('reports.month'),
            t('reports.received'),
            t('reports.approved'),
            t('reports.refused'),
            t('reports.median'),
          ]}
        >
          {report.months.toReversed().map((month) => (
            <Row
              key={month.month}
              cells={[
                format.month(month.month),
                format.number(month.received),
                format.number(month.approved),
                format.number(month.refused),
                month.medianHours === null
                  ? '–'
                  : t('reports.hours', { hours: format.number(Math.round(month.medianHours * 10) / 10) }),
              ]}
            />
          ))}
        </Table>
      </section>
    </>
  );
}

function Shares({
  label,
  shares,
  name,
}: {
  label: string;
  shares: Schema['ReportShare'][];
  name: (of: string) => string;
}) {
  const t = useT();
  const format = useFormat();
  return (
    <Table label={label} columns={[label, t('reports.number')]}>
      {shares.map((share) => (
        <Row
          key={share.name ?? ''}
          cells={[
            share.name === null ? t('reports.unknown') : <bdi key="name">{name(share.name)}</bdi>,
            format.number(share.sites),
          ]}
        />
      ))}
    </Table>
  );
}
