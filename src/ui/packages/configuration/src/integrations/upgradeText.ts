import { useT } from '@watchpoint/i18n';
import type { Message } from './integrationsApi.ts';
import { useIntegrationTexts } from './texts.ts';

const reasons = new Set([
  'notConnected',
  'faulted',
  'connectionLost',
  'cancelled',
  'startedTooOften',
  'oldVersionHung',
  'rightLost',
  'rejected',
]);

/** Why an upgrade or a batch ended: its own reason (`irt.upgrade.*`), else the code of the refusal. */
export function useUpgradeReason() {
  const t = useT('app');
  const texts = useIntegrationTexts();
  return (message: Message | null | undefined, packageId?: string): string => {
    const own = message?.key.startsWith('irt.upgrade.') === true ? message.key.slice('irt.upgrade.'.length) : '';
    return reasons.has(own)
      ? t(`config.integrations.upgrades.reasons.${own}`, { reason: String(message?.args['reason'] ?? '') })
      : texts.message(message, packageId);
  };
}
