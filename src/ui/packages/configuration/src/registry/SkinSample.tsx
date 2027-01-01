import { useT } from '@watchpoint/i18n';
import { Button, cn, navItem, PriorityBars, StateBadge, themeOf, type SkinName, type ThemeName } from '@watchpoint/ui';
import type { CSSProperties } from 'react';

/**
 * A small part of the program in a skin and a theme, whatever the page around it has: navigator, list, alarm and buttons, from the
 * parts the program itself is made of. Only to look at: nothing in it takes a click or is read out.
 */
export function SkinSample(props: { skin: SkinName; theme: ThemeName }) {
  const t = useT('app');
  const sample = (key: string) => t(`config.appearance.sample.${key}`);
  const box = 'rounded-lg border border-wp-border bg-wp-surface shadow-(--wp-shadow)';
  return (
    <div
      inert
      aria-hidden="true"
      data-testid="skin-sample"
      data-skin={props.skin}
      data-theme={props.theme}
      style={
        {
          ...themeOf(props.theme, props.skin),
          colorScheme: props.theme === 'light' ? 'light' : 'dark',
        } as CSSProperties
      }
      className="flex w-full gap-3 overflow-hidden rounded-lg border border-wp-control p-3 font-sans text-sm text-wp-text [background:var(--wp-ground)]"
    >
      <ul className={cn(box, 'w-36 shrink-0 p-1.5 max-md:hidden')}>
        {['devices', 'alarmRules', 'synoptics'].map((section, index) => (
          <li key={section} className={navItem(index === 0)}>
            <span className="truncate">{t(`config.sections.${section}`)}</span>
          </li>
        ))}
      </ul>
      <div className="flex min-w-0 flex-1 flex-col gap-3">
        <ul className={cn(box, 'divide-y divide-wp-border px-3')}>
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
        <div className="flex items-center gap-2 rounded border border-wp-prio-critical bg-wp-prio-critical-bg px-3 py-2">
          <PriorityBars band="critical" />
          <span className="min-w-0 flex-1 truncate font-bold">{sample('alarm')}</span>
          <Button size="sm" variant="primary">
            {t('alarms.actions.acknowledge')}
          </Button>
        </div>
        <div className="flex justify-end gap-2">
          <Button size="sm">{t('form.cancel')}</Button>
          <Button size="sm" variant="primary">
            {t('form.save')}
          </Button>
        </div>
      </div>
    </div>
  );
}
