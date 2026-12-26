import { useQuery, useQueryClient } from '@tanstack/react-query';
import { useT } from '@watchpoint/i18n';
import { useState } from 'react';
import { type Schema, result } from '../api.ts';
import { Button, Checkbox, Done, Problem, useAction } from '../shared/forms.tsx';
import { Loading } from '../shared/Frame.tsx';
import { useApi, useMe } from '../shared/session.tsx';

type Settings = Schema['NotificationSettings'];

/** Which e-mails the person gets (LPT-U-131). */
export function Notifications() {
  const t = useT();
  const api = useApi();
  const settings = useQuery({
    queryKey: ['notifications'],
    queryFn: () => result(api.client.GET('/api/v1/notifications')),
  });
  return (
    <section aria-labelledby="notifications" className="flex max-w-md flex-col gap-3">
      <h2 id="notifications" className="font-semibold">
        {t('account.mails')}
      </h2>
      {settings.data !== undefined ? (
        <Choose saved={settings.data} />
      ) : settings.error !== null ? (
        <Problem error={settings.error} />
      ) : (
        <Loading />
      )}
    </section>
  );
}

function Choose({ saved }: { saved: Settings }) {
  const t = useT();
  const api = useApi();
  const queries = useQueryClient();
  // Only administrators are told that a licence ends.
  const administrator = useMe().roles.some((role) => role === 'customer.admin' || role === 'partner.admin');
  const [settings, setSettings] = useState(saved);
  const [done, setDone] = useState(false);
  const { busy, error, run } = useAction();
  const change = (part: Partial<Settings>) => {
    setDone(false);
    setSettings({ ...settings, ...part });
  };
  return (
    <form
      className="flex flex-col gap-3"
      onSubmit={(event) => {
        event.preventDefault();
        void run(async () => {
          await result(api.client.PUT('/api/v1/notifications', { body: settings }));
          queries.setQueryData(['notifications'], settings);
          setDone(true);
        });
      }}
    >
      {administrator && (
        <Checkbox
          label={t('account.mailRenewals')}
          checked={settings.renewals}
          onChange={(renewals) => change({ renewals })}
        />
      )}
      <Checkbox
        label={t('account.mailLicences')}
        checked={settings.licences}
        onChange={(licences) => change({ licences })}
      />
      {error !== undefined && <Problem error={error} />}
      {done && <Done>{t('account.mailsSaved')}</Done>}
      <Button type="submit" disabled={busy}>
        {t('account.mailsSave')}
      </Button>
    </form>
  );
}
