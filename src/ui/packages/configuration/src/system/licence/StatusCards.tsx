import { formatDateTime, useCulture, useT } from '@watchpoint/i18n';
import { Button, Card, Table } from '@watchpoint/ui';
import { CircleX, ShieldAlert } from 'lucide-react';
import { useUserTimeZone } from '../../drafts/PublishDialog.tsx';
import { CheckIn } from './CheckIn.tsx';
import { WeakNodes } from './WeakNodes.tsx';
import { type LicenceIssue, type UnitShare, usageNames, type LicenceStatus, type UnitsForecast } from './licenceApi.ts';

const dayMs = 24 * 60 * 60 * 1000;

/** Whole days until `until`, never less than none. */
export const daysLeft = (until: string, now: number): number =>
  Math.max(0, Math.ceil((Date.parse(until) - now) / dayMs));

/** The finding in words: a changed security chip has its own, with the likely cause and what to do. */
const issueText = ({ kind, details }: LicenceIssue): string =>
  details?.reason === 'chip_key'
    ? 'config.licence.issues.chipKey'
    : details?.reason === 'chip_unusable'
      ? 'config.licence.issues.chipUnusable'
      : details?.reason === 'parts_unreadable'
        ? 'config.licence.issues.partsUnreadable'
        : `config.licence.issues.${kind}`;

/** What is used without a licence, and what becomes of it: scripts stop at the next start, everything else goes on. */
const unlicensedTexts = ({ kind, details }: LicenceIssue): string[] => {
  if (kind !== 'featureMissing' || !Array.isArray(details?.features)) {
    return [];
  }
  const scripts = ['running', 'stopped', 'unknown'].find((state) => state === details.scripts);
  return [
    ...(details.features.some((feature) => feature !== 'opt.scripting') ? ['config.licence.unlicensed.goesOn'] : []),
    ...(scripts === undefined ? [] : [`config.licence.unlicensed.scripts.${scripts}`]),
  ];
};

/** Whether a new licence for the hardware as it is now repairs the finding. */
const isHardware = ({ kind, details }: LicenceIssue): boolean =>
  kind === 'footprintMismatch' || details?.reason === 'chip_key' || details?.reason === 'chip_unusable';

/** When the time of an issue is over: that of its grace, or the end that it announces. */
const endOf = (issue: LicenceIssue, { licence }: LicenceStatus): string | null =>
  issue.kind === 'termEnding' || issue.kind === 'trialEnding' ? (licence?.validUntil ?? null) : issue.graceUntil;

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
    <div data-testid="licence-status">
      <Card
        {...(serious ? { className: 'border-2 border-wp-state-fault' } : {})}
        title={
          <span className="flex items-center gap-2">
            {serious ? <ShieldAlert className="size-5 text-wp-state-fault-fg" aria-hidden="true" /> : null}
            {t(`config.licence.states.${status.state}`)}
          </span>
        }
      >
        {status.issues.length === 0 ? null : (
          <ul className="text-sm">
            {status.issues
              .map((issue) => [issue, endOf(issue, status)] as const)
              .map(([issue, until]) => (
                <li
                  key={issue.kind}
                  className="flex flex-wrap items-center gap-2"
                  data-testid={`licence-issue-${issue.kind}`}
                >
                  <span>{t(issueText(issue))}</span>
                  {unlicensedTexts(issue).map((text) => (
                    <span key={text}>{t(text)}</span>
                  ))}
                  {typeof issue.details?.first === 'number' && typeof issue.details.second === 'number' ? (
                    <span>
                      {t('config.licence.counts', { first: issue.details.first, second: issue.details.second })}
                    </span>
                  ) : null}
                  {until === null ? null : (
                    <span className="font-semibold">
                      {daysLeft(until, now) === 0
                        ? t('config.licence.graceOver')
                        : t('config.licence.daysLeft', { count: daysLeft(until, now) })}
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
            {licence.modelKind !== 'perpetual' ? null : (
              <>
                <dt>{t('config.licence.releasedOn')}</dt>
                <dd>
                  {status.releasedOn === null
                    ? t('config.licence.notKnown')
                    : new Intl.DateTimeFormat(culture, { dateStyle: 'medium', timeZone: 'UTC' }).format(
                        new Date(status.releasedOn),
                      )}
                </dd>
              </>
            )}
          </dl>
        )}
        {status.checkIn ? <CheckIn checkIn={status.checkIn} /> : null}
        <WeakNodes nodes={status.weakNodes ?? []} />
      </Card>
    </div>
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
    <div data-testid="licence-features">
      <Card title={t('config.licence.features')} className="text-sm">
        {status.usage?.featuresKnown === false ? (
          <p className="text-sm" data-testid="licence-features-unknown">
            {t('config.licence.featuresNotKnown')}
          </p>
        ) : null}
        {all.length === 0 ? (
          status.usage?.featuresKnown === false ? null : (
            <p className="text-sm text-wp-text-muted">{t('config.licence.noFeatures')}</p>
          )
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
                  <span className="ms-2 inline-flex items-center gap-1 align-bottom font-semibold">
                    <CircleX className="size-4" aria-hidden="true" />
                    {t('config.licence.notLicensed')}
                  </span>
                )}
              </li>
            ))}
          </ul>
        )}
      </Card>
    </div>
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
    <Table className="mt-3" data-testid={`licence-units-${by}`}>
      <thead>
        <tr>
          <th scope="col">{t(`config.licence.units.by.${by}`)}</th>
          <th scope="col" className="text-end!">
            {t('config.licence.units.devices')}
          </th>
          <th scope="col" className="text-end!">
            {t('config.licence.units.units')}
          </th>
        </tr>
      </thead>
      <tbody>
        {shares.map((share) => (
          <tr key={share.name}>
            <th scope="row">{name(share.name)}</th>
            <td className="text-end">{number.format(share.devices)}</td>
            <td className="text-end">{number.format(share.units)}</td>
          </tr>
        ))}
      </tbody>
    </Table>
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
  const used = (value: number | null) => (value === null ? t('config.licence.notKnown') : number.format(value));
  const limit = (value: number | null | undefined) =>
    value === null || value === undefined ? t('config.licence.unlimited') : number.format(value);
  return (
    <>
      <div data-testid="licence-usage">
        <Card title={t('config.licence.usage')} className="text-sm">
          <Table>
            <tbody>
              {usageNames.map((name) => (
                <tr key={name} data-testid={`licence-usage-${name}`}>
                  <th scope="row" className="text-start font-normal">
                    {t(`config.licence.quota.${name}`)}
                  </th>
                  <td>{t('config.licence.of', { used: used(usage[name]), limit: limit(quotas?.[name]) })}</td>
                </tr>
              ))}
            </tbody>
          </Table>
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
        </Card>
      </div>
      {licence === null || licence.nodeMatches.length === 0 ? null : (
        <div data-testid="licence-nodes">
          <Card title={t('config.licence.nodes')} className="text-sm">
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
          </Card>
        </div>
      )}
      <Features status={status} />
    </>
  );
}
