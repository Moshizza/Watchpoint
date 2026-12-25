import { formatDateTime, useCulture, useT } from '@watchpoint/i18n';
import { useUserTimeZone } from '../../drafts/PublishDialog.tsx';
import { usageNames, type LicenceStatus, type UnitsForecast } from './licenceApi.ts';

const dayMs = 24 * 60 * 60 * 1000;
const cardClass = 'flex flex-col gap-2 rounded border border-wp-border bg-wp-surface p-3';

/** Whole days until `until`, never less than none. */
export const daysLeft = (until: string, now: number): number =>
  Math.max(0, Math.ceil((Date.parse(until) - now) / dayMs));

/** State, issues with their remaining days, and the licence (LIC §11). */
export function StatusCard({ status }: { status: LicenceStatus }) {
  const t = useT('app');
  const { culture } = useCulture();
  const timeZone = useUserTimeZone();
  // As of the last evaluation of the licence, a few minutes old at most.
  const now = Date.parse(status.evaluatedAt);
  const licence = status.licence;
  return (
    <section className={cardClass} data-testid="licence-status">
      <h2 className="font-semibold">{t(`config.licence.states.${status.state}`)}</h2>
      {status.issues.length === 0 ? null : (
        <ul className="text-sm">
          {status.issues.map((issue) => (
            <li key={issue.kind} data-testid={`licence-issue-${issue.kind}`}>
              {t(`config.licence.issues.${issue.kind}`)}
              {issue.graceUntil === null ? null : (
                <span className="ms-2 text-wp-state-warning-fg">
                  {t('config.licence.daysLeft', { count: daysLeft(issue.graceUntil, now) })}
                </span>
              )}
            </li>
          ))}
        </ul>
      )}
      {licence === null ? null : (
        <dl className="grid grid-cols-[auto_1fr] gap-x-3 text-sm">
          <dt>{t('config.licence.id')}</dt>
          <dd>
            <bdi>{t('config.licence.idVersion', { id: licence.licenceId, version: licence.version })}</bdi>
          </dd>
          <dt>{t('config.licence.edition')}</dt>
          <dd>
            <bdi>{licence.edition}</bdi>
          </dd>
          <dt>{t('config.licence.model')}</dt>
          <dd>{t(`config.licence.models.${licence.modelKind}`)}</dd>
          {licence.validUntil === null ? null : (
            <>
              <dt>{t('config.licence.validUntil')}</dt>
              <dd>{formatDateTime(licence.validUntil, { culture, timeZone, style: 'short' })}</dd>
            </>
          )}
        </dl>
      )}
    </section>
  );
}

/** Use against quotas, what the current draft would add, the nodes' hardware match and the features. */
export function UsageCards({ status, forecast }: { status: LicenceStatus; forecast: UnitsForecast | undefined }) {
  const t = useT('app');
  const { culture } = useCulture();
  const number = new Intl.NumberFormat(culture, { maximumFractionDigits: 1 });
  const { usage, quotas, licence } = status;
  if (usage === null) {
    return null;
  }
  const limit = (value: number | null | undefined) =>
    value === null || value === undefined ? t('config.licence.unlimited') : number.format(value);
  return (
    <>
      <section className={cardClass} data-testid="licence-usage">
        <h2 className="font-semibold">{t('config.licence.usage')}</h2>
        <table className="text-sm">
          <tbody>
            {usageNames.map((name) => (
              <tr key={name} data-testid={`licence-usage-${name}`}>
                <th scope="row" className="text-start font-normal">
                  {t(`config.licence.quota.${name}`)}
                </th>
                <td>{t('config.licence.of', { used: number.format(usage[name]), limit: limit(quotas?.[name]) })}</td>
              </tr>
            ))}
          </tbody>
        </table>
        {forecast === undefined || forecast.added === 0 ? null : (
          <p className="text-sm" data-testid="licence-forecast">
            {t('config.licence.forecast', {
              added: number.format(forecast.added),
              projected: number.format(forecast.projected),
              limit: limit(forecast.limit),
            })}
          </p>
        )}
      </section>
      {licence === null || licence.nodeMatches.length === 0 ? null : (
        <section className={cardClass} data-testid="licence-nodes">
          <h2 className="font-semibold">{t('config.licence.nodes')}</h2>
          <ul className="text-sm">
            {licence.nodeMatches.map((node) => (
              <li key={node.nodeId}>
                <bdi>{node.nodeId}</bdi>
                <span className="ms-2">{t('config.licence.match', { matched: node.matchedCount })}</span>
              </li>
            ))}
          </ul>
        </section>
      )}
      <section className={cardClass} data-testid="licence-features">
        <h2 className="font-semibold">{t('config.licence.features')}</h2>
        {usage.features.length === 0 ? (
          <p className="text-sm text-wp-text-muted">{t('config.licence.noFeatures')}</p>
        ) : (
          <ul className="flex flex-wrap gap-2 text-sm">
            {usage.features.map((feature) => (
              <li key={feature} className="rounded border border-wp-border px-2">
                <bdi>{feature}</bdi>
              </li>
            ))}
          </ul>
        )}
      </section>
    </>
  );
}
