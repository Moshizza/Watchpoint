import { useCulture, useT } from '@watchpoint/i18n';
import { TabLink } from '@watchpoint/operation';
import { cn } from '@watchpoint/ui';
import type { ReactNode } from 'react';
import { useCodeText } from '../shared/problems.ts';
import type { ConnectionState, PackageProblem, PackageRecord } from './integrationsApi.ts';
import { signatureOf, type ShownPackageState } from './packageState.ts';

type Tone = 'good' | 'info' | 'warning' | 'bad' | 'off';

const tones: Record<Tone, string> = {
  good: 'border-wp-state-normal bg-wp-state-normal-bg text-wp-state-normal-fg',
  info: 'border-wp-state-maintenance bg-wp-state-maintenance-bg text-wp-state-maintenance-fg',
  warning: 'border-wp-state-warning bg-wp-state-warning-bg text-wp-state-warning-fg',
  bad: 'border-wp-state-alarm bg-wp-state-alarm-bg text-wp-state-alarm-fg',
  off: 'border-wp-state-disabled bg-wp-state-disabled-bg text-wp-state-disabled-fg',
};

/** A small labelled mark; the text carries the meaning, the colour only repeats it. */
export function Mark(props: { tone: Tone; children: ReactNode; testId?: string }) {
  return (
    <span
      data-testid={props.testId}
      data-tone={props.tone}
      className={cn('inline-flex items-center rounded-full border px-2 py-0.5 text-xs font-medium', tones[props.tone])}
    >
      {props.children}
    </span>
  );
}

const stateTones: Record<ConnectionState, Tone> = {
  configured: 'off',
  disabled: 'off',
  starting: 'info',
  connected: 'good',
  degraded: 'warning',
  reconnecting: 'warning',
  faulted: 'bad',
  stopping: 'info',
};

export const stateTone = (state: ConnectionState): Tone => stateTones[state];

export function ConnectionStateMark(props: { state: ConnectionState; testId?: string }) {
  const t = useT('app');
  return (
    <Mark tone={stateTones[props.state]} {...(props.testId === undefined ? {} : { testId: props.testId })}>
      {t(`config.integrations.states.${props.state}`)}
    </Mark>
  );
}

const packageTones: Record<ShownPackageState, Tone> = {
  found: 'info',
  invalid: 'bad',
  verified: 'info',
  active: 'good',
  superseded: 'warning',
  disabled: 'off',
  removed: 'off',
};

export function PackageStateMark(props: { state: ShownPackageState }) {
  const t = useT('app');
  return (
    <Mark tone={packageTones[props.state]} testId="package-state">
      {t(`config.integrations.packages.states.${props.state}`)}
    </Mark>
  );
}

const signatureTones = {
  watchpoint: 'good',
  builtin: 'good',
  development: 'bad',
  unsigned: 'bad',
  invalid: 'bad',
  untrusted: 'bad',
  unknown: 'off',
} as const;

/** Whether the package's signature can be trusted; a development key is a warning of its own (IRT §4.4). */
export function SignatureMark(props: { record: PackageRecord }) {
  const t = useT('app');
  const status = signatureOf(props.record);
  return (
    <Mark tone={signatureTones[status]} testId="package-signature">
      {t(`config.integrations.packages.signatures.${status}`)}
    </Mark>
  );
}

/** Problems of a package, errors first, each with the file it is about. */
export function PackageProblems(props: { problems: readonly PackageProblem[] }) {
  const t = useT('app');
  const codeText = useCodeText();
  if (props.problems.length === 0) {
    return <p className="text-sm text-wp-text-muted">{t('config.integrations.packages.noProblems')}</p>;
  }
  const errorsFirst = [...props.problems].sort(
    (a, b) => Number(b.severity === 'error') - Number(a.severity === 'error'),
  );
  return (
    <ul className="flex flex-col gap-1 text-sm" data-testid="package-problems">
      {errorsFirst.map((problem, index) => (
        <li key={index} className="flex flex-wrap items-center gap-2">
          <Mark tone={problem.severity === 'error' ? 'bad' : 'warning'}>
            {t(`config.integrations.packages.severities.${problem.severity}`)}
          </Mark>
          <span>{codeText(problem.code, problem.args)}</span>
          {problem.source === '' ? null : (
            <code className="text-xs text-wp-text-muted" dir="ltr">
              {problem.source}
              {problem.path}
            </code>
          )}
        </li>
      ))}
    </ul>
  );
}

/** The pages of the integrations section: connections and packages. */
export function IntegrationTabs(props: { current: 'connections' | 'packages' }) {
  const t = useT('app');
  const pages = [
    { id: 'connections', to: '/config/integrations' },
    { id: 'packages', to: '/config/integrations/packages' },
  ] as const;
  return (
    <nav aria-label={t('config.integrations.pages')} className="flex gap-4 border-b border-wp-border text-sm">
      {pages.map((page) => (
        <span
          key={page.id}
          className={props.current === page.id ? 'border-b-2 border-wp-text pb-1 font-medium' : 'pb-1'}
          aria-current={props.current === page.id ? 'page' : undefined}
        >
          <TabLink to={page.to}>{t(`config.integrations.${page.id}.title`)}</TabLink>
        </span>
      ))}
    </nav>
  );
}

/** One line of a description list. */
export function Fact(props: { label: string; children: ReactNode }) {
  return (
    <div className="flex flex-col">
      <dt className="text-xs text-wp-text-muted">{props.label}</dt>
      <dd className="text-sm">{props.children}</dd>
    </div>
  );
}

/** A list of short texts in the user's language ("a, b and c"). */
export function useListText(): (items: readonly string[]) => string {
  const { culture } = useCulture();
  return (items) => new Intl.ListFormat(culture, { type: 'conjunction' }).format(items);
}
