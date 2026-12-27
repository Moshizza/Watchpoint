import { useT } from '@watchpoint/i18n';
import { useState } from 'react';
import { useOperation } from '../app/context.tsx';
import { buttonClass } from './styles.ts';

/**
 * The web client is not allowed in this network (spec WEB §7). The session is kept: back in an allowed network the person
 * goes on without signing in.
 */
export function NetworkMessage(props: { onBack(): void }) {
  const t = useT('app');
  const { auth } = useOperation();
  const [busy, setBusy] = useState(false);
  const retry = async () => {
    setBusy(true);
    if (await auth.refresh().catch(() => false)) {
      props.onBack();
    } else {
      setBusy(false);
    }
  };
  return (
    <main className="flex min-h-screen flex-col items-center justify-center gap-4 bg-wp-bg p-8 text-wp-text">
      <h1 className="max-w-md text-center text-xl font-semibold">{t('signIn.networkNotAllowed')}</h1>
      <button type="button" className={buttonClass} disabled={busy} onClick={() => void retry()}>
        {t('signIn.networkRetry')}
      </button>
    </main>
  );
}
