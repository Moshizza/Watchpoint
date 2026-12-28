import { useApiMutation, useApiQuery } from '@watchpoint/api-client/react';
import { useCulture, useT } from '@watchpoint/i18n';
import { localize, type LocalizedName } from '@watchpoint/model';
import { useRef, useState } from 'react';
import { StepUpDialog } from '../commands/StepUpDialog.tsx';
import { useErrorText } from '../shared/errors.ts';
import { keptQuery } from '../shared/keptQuery.ts';
import type { Action } from './actions.ts';

/** What the list of automations says of one (`GET /automations`). */
interface AutomationInfo {
  readonly id: string;
  readonly name: LocalizedName;
  readonly enabled: boolean;
  readonly canRun: boolean;
  readonly trigger: string;
  readonly mayStart: boolean;
  readonly needsStepUp: boolean;
}

/** What is known of the start (`GET /automation-runs/{id}`): the server takes it at once and decides a moment later. */
interface StartedRun {
  readonly run: { readonly status: string; readonly error: string | null };
}

const undecided = (known: StartedRun | undefined) =>
  known === undefined || known.run.status === 'requested' || known.run.status === 'queued';

/** Said after a start: that it runs, waits or does not, and why. */
function Outcome({ run }: { run: string }) {
  const t = useT('app');
  const reasons = useT('errors');
  const known = useApiQuery<StartedRun>(
    '/api/v1/automation-runs/{id}',
    { path: { id: run } },
    {
      retry: false,
      // Its log may be some moments behind; what waits long is asked for less often.
      refetchInterval: ({ state }) =>
        undecided(state.data) ? (state.dataUpdateCount + state.errorUpdateCount < 10 ? 1000 : 5000) : false,
    },
  );
  const { status = 'requested', error = null } = known.data?.run ?? {};
  const said =
    status === 'requested'
      ? 'asked'
      : status === 'queued'
        ? 'queued'
        : status === 'skipped'
          ? 'skipped'
          : ['failed', 'timedOut', 'cancelled'].includes(status)
            ? 'unfinished'
            : 'started';
  // The run names a code without its details, so only the texts that need none are shown.
  const reason =
    error === null
      ? undefined
      : /^aut\.(start|run)\./.test(error)
        ? reasons(error)
        : error.startsWith('aut.identity.')
          ? t('synoptics.automation.identity')
          : undefined;
  return (
    <div role="status">
      <p>{t(`synoptics.automation.${said}`)}</p>
      {reason === undefined ? null : <p>{reason}</p>}
    </div>
  );
}

/** Why it cannot be started, the plainest reason first. */
function reasonOf(found: AutomationInfo | undefined): string | undefined {
  return found === undefined
    ? 'gone'
    : found.mayStart
      ? undefined
      : found.trigger !== 'manual'
        ? 'notByHand'
        : !found.enabled
          ? 'off'
          : !found.canRun
            ? 'broken'
            : 'notAllowed';
}

/**
 * Starts an automation from the plan (spec SYN §7.3): asked first, with the rights of whoever presses, and a fresh proof
 * when the server wants one. One card is one start, however often it is pressed or its answer is lost.
 */
export function PlanAutomation({ action }: { action: Extract<Action, { kind: 'automation' }> }) {
  const t = useT('app');
  const { culture } = useCulture();
  const errorText = useErrorText();
  const known = keptQuery(useApiQuery<AutomationInfo[]>('/api/v1/automations', undefined, { staleTime: 60_000 }));
  const start = useApiMutation<{ run: string }>('POST', '/api/v1/automations/{id}/start');
  const [clientKey] = useState(() => crypto.randomUUID().replaceAll('-', ''));
  // Two clicks can come before the button is drawn as disabled.
  const sending = useRef(false);
  const [proving, setProving] = useState(false);
  const refused = known.error?.status === 403;
  if (known.data === undefined && !refused) {
    return known.error === null ? (
      <p role="status">{t('synoptics.loading')}</p>
    ) : (
      <p role="alert">{errorText(known.error).title}</p>
    );
  }
  const found = known.data?.find((a) => a.id === action.automation);
  const reason = refused ? 'notAllowed' : reasonOf(found);
  if (found === undefined || reason !== undefined) {
    return <p role="status">{t(`synoptics.automation.${reason ?? 'gone'}`)}</p>;
  }
  const name = localize(found.name, culture);
  if (start.data !== undefined) {
    return (
      <>
        <h2 className="font-semibold">{name}</h2>
        <Outcome run={start.data.run} />
      </>
    );
  }
  const run = (stepUpToken?: string) => {
    if (sending.current) {
      return;
    }
    sending.current = true;
    start.mutate(
      {
        params: { path: { id: found.id } },
        body: { parameters: action.parameters, clientKey, ...(stepUpToken === undefined ? {} : { stepUpToken }) },
      },
      {
        onSettled: () => {
          sending.current = false;
        },
      },
    );
  };
  return (
    <>
      <h2 className="font-semibold">{t('synoptics.automation.ask', { name })}</h2>
      <button
        type="button"
        className="self-start rounded border border-wp-border px-2 py-1"
        disabled={start.isPending}
        onClick={() => {
          if (found.needsStepUp) {
            setProving(true);
          } else {
            run();
          }
        }}
      >
        {t('synoptics.automation.start')}
      </button>
      {start.error === null ? null : (
        <p role="alert" className="text-wp-state-alarm-fg">
          {errorText(start.error).title}
        </p>
      )}
      <StepUpDialog
        open={proving}
        onCancel={() => {
          setProving(false);
        }}
        onVerified={(token) => {
          setProving(false);
          run(token);
        }}
      />
    </>
  );
}
