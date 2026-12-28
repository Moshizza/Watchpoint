import { useApiMutation, useApiQuery } from '@watchpoint/api-client/react';
import { useCulture, useT } from '@watchpoint/i18n';
import { localize } from '@watchpoint/model';
import { useRef, useState } from 'react';
import { StepUpDialog } from '../commands/StepUpDialog.tsx';
import { useErrorText } from '../shared/errors.ts';
import type { AutomationInfo } from './model.ts';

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
export function whyNoStart(found: AutomationInfo | undefined): string | undefined {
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
 * Starts an automation by hand (spec AUT §6): with the rights of whoever presses, and a fresh proof when the server wants
 * one. One card is one start, however often it is pressed or its answer is lost.
 */
export function StartAutomation(props: {
  automation: AutomationInfo;
  parameters: Readonly<Record<string, unknown>>;
  /** Something that is asked for is missing. */
  disabled?: boolean;
}) {
  const t = useT('app');
  const { culture } = useCulture();
  const errorText = useErrorText();
  const { automation, parameters } = props;
  const start = useApiMutation<{ run: string }>('POST', '/api/v1/automations/{id}/start');
  const [clientKey] = useState(() => crypto.randomUUID().replaceAll('-', ''));
  // Two clicks can come before the button is drawn as disabled.
  const sending = useRef(false);
  const [proving, setProving] = useState(false);
  const name = localize(automation.name, culture);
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
        params: { path: { id: automation.id } },
        body: { parameters, clientKey, ...(stepUpToken === undefined ? {} : { stepUpToken }) },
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
        className="self-start rounded border border-wp-border px-2 py-1 disabled:opacity-50"
        disabled={start.isPending || props.disabled === true}
        onClick={() => {
          if (automation.needsStepUp) {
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
