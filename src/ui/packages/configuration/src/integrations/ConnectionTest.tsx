import { formatNumber, useCulture, useT } from '@watchpoint/i18n';
import { useState } from 'react';
import { PageError } from '../shared/ConfigPage.tsx';
import { buttonClass } from '../shared/Dialog.tsx';
import type { TestRequest, TestResult } from './integrationsApi.ts';
import { Mark } from './parts.tsx';
import { useIntegrationsApi } from './queries.ts';
import { testSteps, type StepOutcome } from './testSteps.ts';
import { useIntegrationTexts } from './texts.ts';

const tones = { passed: 'good', failed: 'bad', notChecked: 'off' } as const satisfies Record<StepOutcome, string>;

/**
 * Tests settings that need not be saved (UIF §7.2, step 3): the steps the server's answer is about, its message and
 * the time the answer took.
 */
export function ConnectionTest(props: {
  /** The request, or undefined while the form has no valid document. */
  request: TestRequest | undefined;
  hasSecrets: boolean;
  onResult?(result: TestResult | undefined): void;
}) {
  const t = useT('app');
  const { culture } = useCulture();
  const texts = useIntegrationTexts();
  const integrations = useIntegrationsApi();
  const [state, setState] = useState<{ result: TestResult; ms: number } | undefined>(undefined);
  const [running, setRunning] = useState(false);
  const [error, setError] = useState<unknown>(undefined);
  const { request, onResult } = props;
  const run = async () => {
    if (request === undefined) {
      return;
    }
    setRunning(true);
    setError(undefined);
    setState(undefined);
    onResult?.(undefined);
    const started = performance.now();
    try {
      const result = await integrations.testConnection(request);
      setState({ result, ms: performance.now() - started });
      onResult?.(result);
    } catch (failure) {
      setError(failure);
    } finally {
      setRunning(false);
    }
  };
  const steps = state === undefined ? undefined : testSteps(state.result, props.hasSecrets);
  const outcome =
    state === undefined ? undefined : !state.result.success ? 'failed' : state.result.message ? 'warning' : 'passed';
  const identity = state?.result.identity;
  return (
    <div className="flex flex-col gap-3">
      <div className="flex items-center gap-2">
        <button
          type="button"
          className={buttonClass}
          disabled={running || request === undefined}
          onClick={() => void run()}
        >
          {t(`config.integrations.test.${state === undefined ? 'run' : 'again'}`)}
        </button>
        {running ? <span role="status">{t('config.integrations.test.running')}</span> : null}
      </div>
      {error === undefined ? null : <PageError error={error} />}
      {state === undefined || steps === undefined || outcome === undefined ? null : (
        <div className="flex flex-col gap-2 text-sm" data-testid="test-result" data-outcome={outcome}>
          <p role="status" className="font-medium">
            {t(`config.integrations.test.outcomes.${outcome}`, {
              seconds: formatNumber(state.ms / 1000, { culture, decimals: 1 }),
            })}
          </p>
          <ul className="flex flex-col gap-1">
            {(['reachability', 'authentication', 'version'] as const).map((step) => (
              <li
                key={step}
                className="flex items-center gap-2"
                data-testid={`test-${step}`}
                data-outcome={steps[step]}
              >
                <Mark tone={tones[steps[step]]}>{t(`config.integrations.test.${steps[step]}`)}</Mark>
                <span>{t(`config.integrations.test.steps.${step}`)}</span>
              </li>
            ))}
          </ul>
          {state.result.message === null ? null : <p>{texts.message(state.result.message, request?.packageId)}</p>}
          {state.result.failure === null ? null : (
            <p className="text-wp-text-muted">{t(`config.integrations.failures.${state.result.failure}`)}</p>
          )}
          {identity == null ? null : (
            <p className="text-wp-text-muted">
              {t('config.integrations.test.identity', {
                model: identity.model ?? t('config.integrations.unknown'),
                version: identity.version ?? t('config.integrations.unknown'),
                serial: identity.serial ?? t('config.integrations.unknown'),
              })}
            </p>
          )}
        </div>
      )}
    </div>
  );
}
