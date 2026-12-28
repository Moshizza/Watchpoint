import { useCallback } from 'react';
import { translateOr, useOperationText } from '../commands/text.ts';
import { useSession } from '../auth/useSession.ts';
import { useCulture } from '@watchpoint/i18n';
import { localize, type LocalizedName } from '@watchpoint/model';

/** The errors whose text needs what a stored code does not keep. */
const ownTexts: Readonly<Record<string, string>> = {
  'reports.datasource.forbidden': 'reportPages.problem.forbidden',
  'reports.parameter.invalid': 'reportPages.problem.parameter',
  'reports.template.not_found': 'reportPages.problem.template',
  'reports.timeout': 'reportPages.problem.timeout',
  'reports.busy': 'reportPages.problem.busy',
};

/** The texts of the report pages. */
export function useReportText() {
  const { t, errorText } = useOperationText();
  const { culture } = useCulture();
  // The zone the server uses for this person's reports.
  const own = useSession()?.user?.['timeZone'];
  const zone = typeof own === 'string' ? own : Intl.DateTimeFormat().resolvedOptions().timeZone;
  const name = useCallback((value: LocalizedName) => localize(value, culture), [culture]);
  /** Why a report made by a schedule, or in the background, is missing. */
  const problem = useCallback(
    (code: string, args?: Record<string, unknown>) => {
      const key = ownTexts[code];
      return key === undefined ? translateOr(t, `errors:${code}`, code, { reason: 'other', ...args }) : t(key);
    },
    [t],
  );
  const time = useCallback(
    (iso: string | null | undefined, timeZone = zone) =>
      iso == null
        ? ''
        : new Intl.DateTimeFormat(culture, {
            dateStyle: 'medium',
            timeStyle: 'short',
            timeZone,
          }).format(new Date(iso)),
    [culture, zone],
  );
  return { t, errorText, name, problem, time, culture, zone };
}
