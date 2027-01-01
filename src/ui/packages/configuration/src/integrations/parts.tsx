import { useT } from '@watchpoint/i18n';
import { TabLink } from '@watchpoint/operation';
import { cn } from '@watchpoint/ui';
import { Check, CircleX, Info, type LucideIcon, Minus, TriangleAlert } from 'lucide-react';
import type { ReactNode } from 'react';
import { useCodeText } from '../shared/problems.ts';
import type { ConnectionState, PackageProblem, PackageRecord } from './integrationsApi.ts';
import { signatureOf, type ShownPackageState } from './packageState.ts';

type Tone = 'good' | 'info' | 'warning' | 'bad' | 'off';

const tones: Record<Tone, { Icon: LucideIcon; className: string }> = {
  good: { Icon: Check, className: 'border-wp-state-normal bg-wp-state-normal-bg text-wp-state-normal-fg' },
  info: {
    Icon: Info,
    className: 'border-wp-state-maintenance bg-wp-state-maintenance-bg text-wp-state-maintenance-fg',
  },
  warning: {
    Icon: TriangleAlert,
    className: 'border-wp-state-warning bg-wp-state-warning-bg text-wp-state-warning-fg',
  },
  // What does not work is a fault: the red of an alarm belongs to alarms.
  bad: { Icon: CircleX, className: 'border-wp-state-fault bg-wp-state-fault-bg text-wp-state-fault-fg' },
  off: { Icon: Minus, className: 'border-wp-state-disabled bg-wp-state-disabled-bg text-wp-state-disabled-fg' },
};

/** A small labelled mark; the text carries the meaning, sign and colour only repeat it. */
export function Mark(props: { tone: Tone; children: ReactNode; testId?: string }) {
  const { Icon, className } = tones[props.tone];
  return (
    <span
      data-testid={props.testId}
      data-tone={props.tone}
      className={cn('inline-flex items-center gap-1 rounded-chip border px-2 py-0.5 text-xs font-semibold', className)}
    >
      <Icon className="size-3.5 shrink-0" aria-hidden="true" />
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
export function IntegrationTabs(props: { current: 'connections' | 'packages' | 'upgrades' }) {
  const t = useT('app');
  const pages = [
    { id: 'connections', to: '/config/integrations' },
    { id: 'packages', to: '/config/integrations/packages' },
    { id: 'upgrades', to: '/config/integrations/upgrades' },
  ] as const;
  return (
    <nav
      aria-label={t('config.integrations.pages')}
      className="flex flex-wrap gap-1 border-b border-wp-border text-sm font-semibold"
    >
      {pages.map((page) => (
        <TabLink
          key={page.id}
          to={page.to}
          aria-current={props.current === page.id ? 'page' : undefined}
          className={cn(
            '-mb-px inline-flex min-h-10.5 items-center border-b-3 px-3',
            props.current === page.id ? 'border-wp-accent' : 'border-transparent text-wp-text-muted hover:text-wp-text',
          )}
        >
          {t(`config.integrations.${page.id}.title`)}
        </TabLink>
      ))}
    </nav>
  );
}

/** One line of a description list. */
export function Fact(props: { label: string; children: ReactNode }) {
  return (
    <div className="flex min-w-0 flex-col">
      <dt className="text-xs text-wp-text-muted">{props.label}</dt>
      <dd className="text-sm wrap-anywhere">{props.children}</dd>
    </div>
  );
}
