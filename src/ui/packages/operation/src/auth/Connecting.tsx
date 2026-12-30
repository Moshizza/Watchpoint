import { useT } from '@watchpoint/i18n';

/** After this long without an answer a page that starts says that it is connecting; mostly the answer is there before. */
export const connectingAfterMs = 300;

/** The page while the node is asked for the session of before (spec UIO §4.2). */
export function Connecting() {
  const t = useT('app');
  return (
    <main className="flex min-h-screen items-center justify-center bg-wp-bg p-8 text-wp-text">
      <p role="status">{t('connection.connecting')}</p>
    </main>
  );
}
