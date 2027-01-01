import { useT } from '@watchpoint/i18n';
import {
  Button,
  cn,
  navItem,
  PriorityBadge,
  PriorityBars,
  priorityColours,
  StateBadge,
  stateColours,
  themeOf,
  type OverallState,
  type OwnColours,
  type PriorityBand,
  type SkinName,
  type ThemeName,
} from '@watchpoint/ui';
import type { CSSProperties } from 'react';

/**
 * A small part of the program in a skin and a theme, with the colours of the site, whatever the page around it has: the areas of the screen
 * where they are, every state and priority, and buttons, from the parts the program itself is made of. Only to look at: nothing in it takes
 * a click or is read out.
 */
export function SkinSample(props: { skin: SkinName; theme: ThemeName; colours?: OwnColours }) {
  const t = useT('app');
  const sample = (key: string) => t(`config.appearance.sample.${key}`);
  const area = 'rounded-lg shadow-(--wp-shadow) ring-1 ring-wp-frame-border';
  return (
    <div
      inert
      aria-hidden="true"
      data-testid="skin-sample"
      data-skin={props.skin}
      data-theme={props.theme}
      style={
        {
          ...themeOf(props.theme, props.skin, props.colours),
          colorScheme: props.theme === 'light' ? 'light' : 'dark',
        } as CSSProperties
      }
      className="flex w-full gap-3 overflow-hidden rounded-lg border border-wp-control p-3 font-sans text-sm text-wp-text [background:var(--wp-ground)]"
    >
      <ul className={cn(area, 'w-36 shrink-0 bg-wp-side p-1.5 max-md:hidden')}>
        {['devices', 'alarmRules', 'synoptics'].map((section, index) => (
          <li key={section} className={navItem(index === 0)}>
            <span className="truncate">{t(`config.sections.${section}`)}</span>
          </li>
        ))}
      </ul>
      <div className="flex min-w-0 flex-1 flex-col gap-3">
        <div className={cn(area, 'flex justify-end gap-2 bg-wp-bar p-2')}>
          <Button size="sm">{t('form.cancel')}</Button>
          <Button size="sm" variant="primary">
            {t('form.save')}
          </Button>
        </div>
        <ul className="divide-y divide-wp-border rounded-lg border border-wp-border bg-wp-surface px-3 shadow-(--wp-shadow)">
          {(
            [
              ['door', 'alarm'],
              ['camera', 'fault'],
              ['server', 'normal'],
            ] as const
          ).map(([name, state]) => (
            <li key={name} className="flex min-h-10 items-center justify-between gap-2">
              <span className="min-w-0">
                <span className="block truncate font-semibold">{sample(name)}</span>
                <span className="block truncate text-xs text-wp-text-muted">{sample('place')}</span>
              </span>
              <StateBadge state={state} />
            </li>
          ))}
        </ul>
        <div className={cn(area, 'bg-wp-list p-2')}>
          <div className="flex items-center gap-2 rounded border border-wp-prio-critical bg-wp-prio-critical-bg px-3 py-2">
            <PriorityBars band="critical" />
            <span className="min-w-0 flex-1 truncate font-bold">{sample('alarm')}</span>
            <Button size="sm" variant="primary">
              {t('alarms.actions.acknowledge')}
            </Button>
          </div>
        </div>
      </div>
      <div className={cn(area, 'flex w-44 shrink-0 flex-col items-start gap-1.5 bg-wp-panel p-3 max-sm:hidden')}>
        {stateColours.map((name) => (
          <StateBadge key={name} state={name.slice('state-'.length) as OverallState} />
        ))}
        {priorityColours.map((name) => (
          <PriorityBadge key={name} band={name.slice('prio-'.length) as PriorityBand} />
        ))}
      </div>
    </div>
  );
}
