import { formatDateTime, useCulture, useT } from '@watchpoint/i18n';
import { Button } from '@watchpoint/ui';
import { ShieldAlert } from 'lucide-react';
import { useUserTimeZone } from '../../drafts/PublishDialog.tsx';
import { type LicenceIssue, type UnitShare, usageNames, type LicenceStatus, type UnitsForecast } from './licenceApi.ts';

const dayMs = 24 * 60 * 60 * 1000;
const cardClass = 'flex flex-col gap-2 rounded border border-wp-border bg-wp-surface p-3';

/** Whole days until `until`, never less than none. */
export const daysLeft = (until: string, now: number): number =>
  Math.max(0, Math.ceil((Date.parse(until) - now) / dayMs));

/** The finding in words: a changed security chip has its own, with the likely cause and what to do. */
const issueText = ({ kind, details }: LicenceIssue): string =>
  details?.reason === 'chip_key'
    ? 'config.licence.issues.chipKey'
    : details?.reason === 'chip_unusable'
      ? 'config.licence.issues.chipUnusable'
      : `config.licence.issues.${kind}`;

/** Whether a new licence for the hardware as it is now repairs the finding. */
const isHardware = ({ kind, details }: LicenceIssue): boolean =>
  kind === 'footprintMismatch' || details?.reason === 'chip_key' || details?.reason === 'chip_unusable';

/** State, issues with their remaining days, and the licence (LIC §11). */
export function StatusCard({ status, onRehost }: { status: LicenceStatus; onRehost?: (() => void) | undefined }) {
  const t = useT('app');
  const { culture } = useCulture();
  const timeZone = useUserTimeZone();
  // As of the last evaluation of the licence, a few minutes old at most.
  const now = Date.parse(status.evaluatedAt);
  const licence = status.licence;
  const serious = status.state === 'restricted' || status.state === 'unlicensed';
  return (
    <section
      className={serious ? `${cardClass} border-2 border-wp-state-alarm-fg` : cardClass}
      data-testid="licence-status"
    >
      <h2 className="flex items-center gap-2 font-semibold">
        {serious ? <ShieldAlert className="h-5 w-5 text-wp-state-alarm-fg" aria-hidden="true" /> : null}
        {t(`config.licence.states.${status.state}`)}
      </h2>
      {status.issues.length === 0 ? null : (
        <ul className="text-sm">
          {status.issues.map((issue) => (
            <li key={issue.kind} className="flex gap-2" data-testid={`licence-issue-${issue.kind}`}>
              <span>{t(issueText(issue))}</span>
              {typeof issue.details?.first === 'number' && typeof issue.details.second === 'number' ? (
                <span>{t('config.licence.counts', { first: issue.details.first, second: issue.details.second })}</span>
              ) : null}
              {issue.graceUntil === null ? null : (
                <span className="text-wp-state-warning-fg">
                  {daysLeft(issue.graceUntil, now) === 0
                    ? t('config.licence.graceOver')
                    : t('config.licence.daysLeft', { count: daysLeft(issue.graceUntil, now) })}
                </span>
              )}
              {onRehost === undefined || !isHardware(issue) ? null : (
                <Button size="sm" onClick={onRehost}>
                  {t('config.licence.rehost')}
                </Button>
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
            <bdi>
              {['essential', 'professional', 'enterprise'].includes(licence.edition)
                ? t(`config.licence.editions.${licence.edition}`)
                : licence.edition}
            </bdi>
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

/** The options and integrations: what the licence includes, and what is used without being included. */
function Features({ status }: { status: LicenceStatus }) {
  const t = useT('app');
  const used = new Set(status.usage?.features ?? []);
  const licensed = new Set(status.licensedFeatures ?? []);
  const all = [...new Set([...licensed, ...used])].sort();
  const name = (key: string) => {
    if (key.startsWith('int.')) {
      return t('config.licence.integration', { name: key.slice(4) });
    }
    const known = t(`config.licence.featureNames.${key}`);
    return known.startsWith('⟦') ? key : known;
  };
  return (
    <section className={cardClass} data-testid="licence-features">
      <h2 className="font-semibold">{t('config.licence.features')}</h2>
      {all.length === 0 ? (
        <p className="text-sm text-wp-text-muted">{t('config.licence.noFeatures')}</p>
      ) : (
        <ul className="text-sm">
          {all.map((key) => (
            <li key={key} data-testid={`licence-feature-${key}`}>
              <bdi>{name(key)}</bdi>
              {licensed.has(key) ? (
                <span className="ms-2 text-wp-text-muted">
                  {t(used.has(key) ? 'config.licence.inUse' : 'config.licence.included')}
                </span>
              ) : (
                <span className="ms-2 font-semibold text-wp-state-alarm-fg">{t('config.licence.notLicensed')}</span>
              )}
            </li>
          ))}
        </ul>
      )}
    </section>
  );
}

/** The device units by class or by category; the parts add up to the total above them. */
function Units({ by, shares, number }: { by: 'class' | 'category'; shares: UnitShare[]; number: Intl.NumberFormat }) {
  const t = useT('app');
  const name = (id: string) =>
    by === 'class' || id === 'unknown' ? t(`config.licence.units.${id}`) : t(`config.alarms.categories.${id}`);
  if (shares.length === 0) {
    return null;
  }
  return (
    <table className="mt-3 text-sm" data-testid={`licence-units-${by}`}>
      <thead>
        <tr className="text-start text-wp-text-muted">
          <th scope="col" className="pe-4 text-start font-normal">
            {t(`config.licence.units.by.${by}`)}
          </th>
          <th scope="col" className="pe-4 text-end font-normal">
            {t('config.licence.units.devices')}
          </th>
          <th scope="col" className="text-end font-normal">
            {t('config.licence.units.units')}
          </th>
        </tr>
      </thead>
      <tbody>
        {shares.map((share) => (
          <tr key={share.name}>
            <th scope="row" className="pe-4 text-start font-normal">
              {name(share.name)}
            </th>
            <td className="pe-4 text-end">{number.format(share.devices)}</td>
            <td className="text-end">{number.format(share.units)}</td>
          </tr>
        ))}
      </tbody>
    </table>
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
        <Units by="class" shares={usage.unitsByClass} number={number} />
        <Units by="category" shares={usage.unitsByCategory} number={number} />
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
                <bdi>{status.nodeNames?.[node.nodeId] ?? node.nodeId}</bdi>
                <span className="ms-2">{t('config.licence.match', { matched: node.matchedCount })}</span>
                {node.chipKey === null ? null : (
                  <span className="ms-2">{t(`config.licence.chip.${node.chipKey ? 'matches' : 'differs'}`)}</span>
                )}
              </li>
            ))}
          </ul>
        </section>
      )}
      <Features status={status} />
    </>
  );
}
