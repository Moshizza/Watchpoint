import { ApiError, NetworkError } from '@watchpoint/api-client';
import { useT } from '@watchpoint/i18n';
import { useState } from 'react';
import { useOperation } from '../app/context.tsx';
import { useErrorText } from '../shared/errors.ts';
import { buttonClass } from './styles.ts';

/** The node did not answer, or could not look at the session. */
function isUnanswered(error: unknown): boolean {
  return error instanceof NetworkError || (error instanceof ApiError && error.status >= 500);
}

/** After a refresh that failed with `error` there may still be a session to go on with. */
export function mayGoOn(error: unknown): boolean {
  return isUnanswered(error) || (error instanceof ApiError && error.code === 'identity.web.network_not_allowed');
}

/**
 * The web client is not allowed in this network (spec WEB §7). The session is kept: back in an allowed network the person
 * goes on without signing in. `onOver`: there is no session any more.
 */
export function NetworkMessage(props: { onBack(): void; onOver(): void }) {
  const t = useT('app');
  const { auth } = useOperation();
  const errorText = useErrorText();
  const [busy, setBusy] = useState(false);
  const [unanswered, setUnanswered] = useState<unknown>();
  const retry = async () => {
    setBusy(true);
    setUnanswered(undefined);
    if (await auth.refresh()) {
      props.onBack();
      return;
    }
    const error = auth.refreshError;
    if (!mayGoOn(error)) {
      props.onOver();
      return;
    }
    setUnanswered(isUnanswered(error) ? error : undefined);
    setBusy(false);
  };
  return (
    <main className="flex min-h-screen flex-col items-center justify-center gap-4 bg-wp-bg p-8 text-wp-text">
      <h1 className="max-w-md text-center text-xl font-semibold">{t('signIn.networkNotAllowed')}</h1>
      {unanswered === undefined ? null : <p role="alert">{errorText(unanswered).title}</p>}
      <button type="button" className={buttonClass} disabled={busy} onClick={() => void retry()}>
        {t('signIn.networkRetry')}
      </button>
    </main>
  );
}
