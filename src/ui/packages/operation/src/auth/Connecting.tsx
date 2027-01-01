import { Loading } from '@watchpoint/ui';
import { LonePage } from './LonePage.tsx';
import { useT } from '@watchpoint/i18n';

/** After this long without an answer a page that starts says that it is connecting; mostly the answer is there before. */
export const connectingAfterMs = 300;

/** The page while the node is asked for the session of before (spec UIO §4.2). */
export function Connecting() {
  const t = useT('app');
  return (
    <LonePage>
      <Loading label={t('connection.connecting')} />
    </LonePage>
  );
}
