import { formatDateTime, useCulture, useT } from '@watchpoint/i18n';
import { Message } from '@watchpoint/ui';
import { useUserTimeZone } from '../../drafts/PublishDialog.tsx';
import type { LicenceStatus } from './licenceApi.ts';

/** The check-in of an online-validated licence: the last one, and why none is possible or the last one failed (LIC §9). */
export function CheckIn({ checkIn }: { checkIn: NonNullable<LicenceStatus['checkIn']> }) {
  const t = useT('app');
  const { culture } = useCulture();
  const timeZone = useUserTimeZone();
  const { portalMissing, lastSuccessAt, failure } = checkIn;
  return (
    <div className="mt-3 text-sm" data-testid="licence-check-in">
      <p>
        {lastSuccessAt === null
          ? t('config.licence.checkIn.none')
          : t('config.licence.checkIn.last', {
              time: formatDateTime(lastSuccessAt, { culture, timeZone, style: 'short' }),
            })}
      </p>
      {portalMissing ? (
        <Message tone="warning">{t('config.licence.checkIn.portalMissing')}</Message>
      ) : failure === null ? null : (
        <Message tone="warning">
          {t('config.licence.checkIn.failed', { reason: t(`config.licence.checkIn.reasons.${failure}`) })}
        </Message>
      )}
    </div>
  );
}
