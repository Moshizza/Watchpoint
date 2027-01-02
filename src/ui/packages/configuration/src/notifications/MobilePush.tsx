import { useQuery, useQueryClient } from '@tanstack/react-query';
import type { ApiClient } from '@watchpoint/api-client';
import { formatDateTime, useCulture, useT } from '@watchpoint/i18n';
import { useOperation } from '@watchpoint/operation';
import { Button, Field, Message, TextArea } from '@watchpoint/ui';
import { useState } from 'react';
import { useUserTimeZone } from '../drafts/PublishDialog.tsx';
import { PageError } from '../shared/ConfigPage.tsx';
import { channelsKey } from './channels.ts';

/** How the site stands with the push relay (PSH §4.2). */
export interface PushState {
  available: boolean;
  registeredAt: string | null;
  problem: string | null;
  problemSince: string | null;
  phones: number;
  pending: number;
}

const root = '/api/v1/notifications/push';
const pushKey = ['notifications', 'push'] as const;

const pushApi = (api: ApiClient) => ({
  state: async () => (await api.send<PushState>('GET', root)).body,
  register: async (code: string) =>
    (await api.send<PushState>('POST', `${root}/registration`, { body: { code } })).body,
});

/** The code of the licensing portal: used once, and never shown again. */
function Registration(props: { onDone(): void; onCancel: (() => void) | undefined }) {
  const t = useT('app');
  const { api } = useOperation();
  const queryClient = useQueryClient();
  const [code, setCode] = useState('');
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<unknown>(undefined);
  const register = async () => {
    setBusy(true);
    setError(undefined);
    try {
      queryClient.setQueryData<PushState>(pushKey, await pushApi(api).register(code.trim()));
      // The first registration makes the channel.
      void queryClient.invalidateQueries({ queryKey: channelsKey });
      setCode('');
      props.onDone();
    } catch (failure) {
      setError(failure);
    } finally {
      setBusy(false);
    }
  };
  return (
    <form
      className="flex max-w-xl flex-col items-start gap-2"
      onSubmit={(event) => {
        event.preventDefault();
        void register();
      }}
    >
      <Field
        label={t('config.notifications.push.code')}
        hint={t('config.notifications.push.codeHint')}
        className="w-full"
      >
        <TextArea
          dir="ltr"
          rows={3}
          spellCheck={false}
          autoComplete="off"
          value={code}
          onChange={(event) => {
            setCode(event.target.value);
          }}
        />
      </Field>
      <div className="flex gap-2">
        <Button type="submit" size="sm" variant="primary" disabled={busy || code.trim() === ''}>
          {t('config.notifications.push.register')}
        </Button>
        {props.onCancel === undefined ? null : (
          <Button size="sm" disabled={busy} onClick={props.onCancel}>
            {t('config.notifications.push.cancel')}
          </Button>
        )}
      </div>
      {error === undefined ? null : <PageError error={error} />}
    </form>
  );
}

/** *Mobile push* (PSH §4.2): whether it works, what helps when it does not, and the registration of the site. */
export function MobilePush(props: { canEdit: boolean }) {
  const t = useT('app');
  const errors = useT('errors');
  const { culture } = useCulture();
  const timeZone = useUserTimeZone();
  const { api } = useOperation();
  const [again, setAgain] = useState(false);
  const push = useQuery({
    queryKey: pushKey,
    queryFn: () => pushApi(api).state(),
    refetchInterval: 30_000,
    refetchOnMount: 'always',
  });
  const state = push.data;
  const at = (value: string) => formatDateTime(value, { culture, timeZone, style: 'short' });
  const problem = state?.problem ?? undefined;
  const registered = state !== undefined && state.registeredAt !== null;
  return (
    <section aria-label={t('config.notifications.push.title')} className="flex flex-col gap-2 text-sm">
      <h2 className="text-base font-semibold">{t('config.notifications.push.title')}</h2>
      <p className="max-w-xl text-wp-text-muted">{t('config.notifications.push.about')}</p>
      {push.error === null ? null : <PageError error={push.error} />}
      {state === undefined ? null : (
        <div data-testid="push-state" data-problem={problem} className="flex flex-col items-start gap-2">
          {problem !== undefined ? (
            <Message tone={registered ? 'error' : 'info'}>
              {errors(problem)}
              {state.problemSince === null
                ? null
                : ` ${t('config.notifications.push.since', { since: at(state.problemSince) })}`}
            </Message>
          ) : null}
          {state.registeredAt !== null ? (
            <p>
              {problem === undefined ? `${t('config.notifications.push.works')} ` : null}
              {t('config.notifications.push.registered', { at: at(state.registeredAt) })}
            </p>
          ) : null}
          <p>
            {t('config.notifications.push.phones', { count: state.phones })}
            {state.pending > 0 ? ` ${t('config.notifications.push.pending', { count: state.pending })}` : null}
          </p>
          {!props.canEdit || !state.available ? null : !registered || again ? (
            <Registration
              onDone={() => {
                setAgain(false);
              }}
              onCancel={
                registered
                  ? () => {
                      setAgain(false);
                    }
                  : undefined
              }
            />
          ) : (
            <Button
              size="sm"
              onClick={() => {
                setAgain(true);
              }}
            >
              {t('config.notifications.push.again')}
            </Button>
          )}
        </div>
      )}
    </section>
  );
}
