import { useT } from '@watchpoint/i18n';
import { Message } from '@watchpoint/ui';
import { useAutomations } from '../automations/hooks.ts';
import { StartAutomation, whyNoStart } from '../automations/StartAutomation.tsx';
import { useErrorText } from '../shared/errors.ts';
import type { Action } from './actions.ts';

/** Starts an automation from the plan (spec SYN §7.3): asked first. */
export function PlanAutomation({ action }: { action: Extract<Action, { kind: 'automation' }> }) {
  const t = useT('app');
  const errorText = useErrorText();
  const known = useAutomations();
  const refused = known.error?.status === 403;
  if (known.data === undefined && !refused) {
    return known.error === null ? (
      <p role="status">{t('synoptics.loading')}</p>
    ) : (
      <Message tone="error">{errorText(known.error).title}</Message>
    );
  }
  const found = known.data?.find((a) => a.id === action.automation);
  const reason = refused ? 'notAllowed' : whyNoStart(found);
  if (found === undefined || reason !== undefined) {
    return <p role="status">{t(`synoptics.automation.${reason ?? 'gone'}`)}</p>;
  }
  return <StartAutomation automation={found} parameters={action.parameters} />;
}
