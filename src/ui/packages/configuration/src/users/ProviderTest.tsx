import { useMutation } from '@tanstack/react-query';
import { useT } from '@watchpoint/i18n';
import { useState } from 'react';
import { Mark } from '../integrations/parts.tsx';
import { PageError } from '../shared/ConfigPage.tsx';
import { buttonClass } from '../shared/Dialog.tsx';
import { useProvidersApi, type ProviderFields } from './providersApi.ts';

const tones = { passed: 'good', failed: 'bad', notChecked: 'off' } as const;

/**
 * Tests the settings as they are in the form (IDN §8.1): the steps on each server, and for a login what a sign-in would
 * read of the person. The parent gives it another `key` when the settings change: an old answer says nothing about them.
 */
export function ProviderTest(props: { id: string | undefined; provider: ProviderFields & { secret?: string } }) {
  const t = useT('app');
  const api = useProvidersApi();
  const [login, setLogin] = useState('');
  const { id, provider } = props;
  const test = useMutation({
    mutationFn: () =>
      api.test({
        ...(id === undefined ? {} : { id }),
        provider,
        ...(login.trim() === '' ? {} : { login: login.trim() }),
      }),
  });
  const person = test.data?.person ?? null;
  return (
    <section className="flex flex-col gap-2 text-sm" aria-label={t('config.users.directories.test.title')}>
      <h2 className="font-semibold">{t('config.users.directories.test.title')}</h2>
      {provider.kind === 'ldap' ? (
        <label className="flex flex-col gap-1">
          {t('config.users.directories.test.login')}
          <input
            className="rounded border border-wp-border bg-wp-surface px-2 py-1"
            value={login}
            dir="ltr"
            onChange={(event) => {
              setLogin(event.target.value);
            }}
          />
        </label>
      ) : null}
      <div className="flex items-center gap-2">
        <button
          type="button"
          className={buttonClass}
          disabled={test.isPending}
          onClick={() => {
            test.mutate();
          }}
        >
          {t('config.users.directories.test.run')}
        </button>
        {test.isPending ? <span role="status">{t('config.integrations.test.running')}</span> : null}
      </div>
      {test.error === null ? null : <PageError error={test.error} />}
      {test.data === undefined ? null : (
        <div data-testid="provider-test" data-passed={test.data.passed} className="flex flex-col gap-3">
          <p role="status" className="font-medium">
            {t(`config.users.directories.test.${test.data.passed ? 'passed' : 'failed'}`)}
          </p>
          {test.data.servers.map((server) => (
            <div key={server.address} data-testid="provider-test-server">
              <p dir="ltr" className="font-mono">
                {server.address}
              </p>
              <ul className="flex flex-col gap-1">
                {server.steps.map((step) => (
                  <li key={step.step} data-step={step.step} className="flex flex-wrap items-center gap-2">
                    <Mark tone={tones[step.outcome]}>{t(`config.integrations.test.${step.outcome}`)}</Mark>
                    <span>{t(`config.users.directories.test.steps.${step.step}`)}</span>
                    {step.reason === null ? null : (
                      <span className="text-wp-text-muted">
                        {t(`config.users.directories.test.reasons.${step.reason}`)}
                      </span>
                    )}
                  </li>
                ))}
              </ul>
            </div>
          ))}
          {person === null ? null : (
            <dl data-testid="provider-test-person" className="grid grid-cols-[auto_1fr] gap-x-3">
              <dt>{t('config.users.identity.displayName')}</dt>
              <dd>
                <bdi>{person.displayName ?? '—'}</bdi>
              </dd>
              <dt>{t('config.users.identity.email')}</dt>
              <dd dir="ltr">{person.email ?? '—'}</dd>
              <dt>{t('config.users.identity.phone')}</dt>
              <dd dir="ltr">{person.phone ?? '—'}</dd>
              <dt>{t('config.users.directories.test.groups', { count: person.groupCount })}</dt>
              <dd>
                <ul dir="ltr" className="break-all">
                  {person.groups.map((group) => (
                    <li key={group}>{group}</li>
                  ))}
                </ul>
              </dd>
              <dt>{t('config.users.directories.test.mappings')}</dt>
              <dd>
                {person.mappings.length === 0
                  ? t('config.users.directories.test.noMapping')
                  : person.mappings.map((index) => provider.mappings[index]?.group ?? String(index + 1)).join('; ')}
              </dd>
            </dl>
          )}
        </div>
      )}
    </section>
  );
}
