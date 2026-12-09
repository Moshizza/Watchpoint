import { useCulture } from '@watchpoint/i18n';
import { useCallback } from 'react';
import { translateOr, useOperationText } from '../commands/text.ts';
import type { AlarmItem } from './model.ts';

/** The texts of the alarm screens: title, band, state, and times in the site's time zone. */
export function useAlarmText() {
  const base = useOperationText();
  const { t } = base;
  const { culture } = useCulture();
  /** The alarm title (`types` bundle first, then the app bundle) with its arguments; the rule key otherwise. */
  const title = useCallback(
    (alarm: Pick<AlarmItem, 'titleKey' | 'titleArgs' | 'ruleKey'>) =>
      translateOr(
        t,
        `types:${alarm.titleKey}`,
        translateOr(t, alarm.titleKey, alarm.ruleKey, alarm.titleArgs),
        alarm.titleArgs,
      ),
    [t],
  );
  const band = useCallback((name: string) => translateOr(t, `alarms.bands.${name}`, name), [t]);
  const state = useCallback((name: string) => translateOr(t, `alarms.states.${name}`, name), [t]);
  /** A time in `zone` (the site's), in the user's culture. */
  const time = useCallback(
    (iso: string | null | undefined, zone: string | undefined) => {
      if (iso == null || iso === '') {
        return '';
      }
      const date = new Date(iso);
      try {
        return new Intl.DateTimeFormat(culture, {
          dateStyle: 'short',
          timeStyle: 'medium',
          ...(zone === undefined ? {} : { timeZone: zone }),
        }).format(date);
      } catch {
        return new Intl.DateTimeFormat(culture, { dateStyle: 'short', timeStyle: 'medium' }).format(date);
      }
    },
    [culture],
  );
  return { ...base, title, band, state, time, culture };
}
