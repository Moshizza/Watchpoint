import { setReaderTimeZone } from '@watchpoint/i18n';
import { useEffect } from 'react';
import { useOperation } from '../app/context.tsx';
import { useSession } from '../auth/useSession.ts';
import { useSiteTimeZone } from '../shared/siteTime.ts';
import { useTabs } from './tabs.tsx';

/**
 * Gives the texts the time zone of the side on screen (UIC §8.2), so that a time in a message reads like the others beside it:
 * the site's, or the person's where the side shows its times in that one. Without the shell it is the browser's.
 */
export function ReaderTimeZone() {
  const { extensions } = useOperation();
  const { side } = useTabs();
  const site = useSiteTimeZone();
  const profile = useSession()?.user?.['timeZone'];
  const ofPerson = extensions.some((extension) => extension.side?.id === side && extension.side.timesOf === 'person');
  const own = typeof profile === 'string' && profile !== '' ? profile : undefined;
  const zone = ofPerson ? own : site;
  useEffect(() => {
    setReaderTimeZone(zone, own);
    return () => setReaderTimeZone(undefined);
  }, [zone, own]);
  return null;
}
