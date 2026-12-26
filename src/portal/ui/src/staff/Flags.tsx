import { useQuery, useQueryClient } from '@tanstack/react-query';
import { useT } from '@watchpoint/i18n';
import { type FormEvent, type ReactNode, useState } from 'react';
import { Link } from 'react-router';
import { type Schema, result } from '../api.ts';
import { useFormat } from '../shared/format.ts';
import { Button, Field, Problem, useAction } from '../shared/forms.tsx';
import { Loading, Title } from '../shared/Frame.tsx';
import { useApi } from '../shared/session.tsx';
import { Facts } from '../shared/Table.tsx';

type Flag = Schema['FlagView'];

/** What the portal noticed about installations. A person looks at each and closes it with a remark. */
export function Flags() {
  const t = useT();
  const api = useApi();
  const flags = useQuery({ queryKey: ['flags'], queryFn: () => result(api.client.GET('/api/v1/flags')) });
  return (
    <>
      <Title>{t('flags.title')}</Title>
      <p>{t('flags.text')}</p>
      {flags.error !== null && <Problem error={flags.error} />}
      {flags.isPending ? (
        <Loading />
      ) : flags.data?.length === 0 ? (
        <p>{t('flags.none')}</p>
      ) : (
        flags.data?.map((flag) => <One key={flag.id} flag={flag} />)
      )}
    </>
  );
}

function One({ flag }: { flag: Flag }) {
  const t = useT();
  const api = useApi();
  const format = useFormat();
  const queries = useQueryClient();
  const { busy, error, run } = useAction();
  const heading = `flag-${flag.id}`;
  return (
    <section aria-labelledby={heading} className="flex flex-col gap-3 rounded-md border border-wp-border p-3">
      <h2 id={heading} className="font-semibold">
        {t(`flags.kinds.${flag.kind}`)}
      </h2>
      <Facts
        facts={[
          [
            t('sites.site'),
            <Link key="site" to={`/sites/${encodeURIComponent(flag.installationId)}`} className="underline">
              <bdi>{flag.siteName}</bdi>
            </Link>,
          ],
          [t('sites.customer'), <bdi key="customer">{flag.customerName}</bdi>],
          [t('flags.raisedAt'), format.time(flag.raisedAt)],
          [t('flags.reason'), <Reason key="reason" flag={flag} />],
        ]}
      />
      <RemarkForm
        action={t('flags.close')}
        busy={busy}
        error={error}
        submit={(remark) =>
          void run(async () => {
            await result(
              api.client.POST('/api/v1/flags/{id}/close', { params: { path: { id: flag.id } }, body: { remark } }),
            );
            await Promise.all(['flags', 'sites'].map((key) => queries.invalidateQueries({ queryKey: [key] })));
          })
        }
      />
    </section>
  );
}

function Reason({ flag }: { flag: Flag }) {
  const t = useT();
  const format = useFormat();
  switch (flag.kind) {
    case 'requestWithOtherKey': {
      const { requestId, sameHardware } = flag.reason as { requestId: string; sameHardware: boolean };
      return (
        <>
          {t(sameHardware ? 'flags.sameHardware' : 'flags.otherHardware')}{' '}
          <Link to={`/requests/${requestId}`} className="underline">
            {t('flags.request')}
          </Link>
        </>
      );
    }
    case 'checkInWithOtherKey': {
      const { licenceId, version } = flag.reason as { licenceId: string; version: number };
      return <bdi>{t('review.licence', { number: licenceId, version })}</bdi>;
    }
    case 'checkInsTooOften':
      return (
        <ul>
          {(flag.reason as { checkIns: { at: string; minutesAfterTheOneBefore: number }[] }).checkIns.map((one) => (
            <li key={one.at}>
              {t('flags.tooSoon', { at: format.time(one.at), minutes: format.number(one.minutesAfterTheOneBefore) })}
            </li>
          ))}
        </ul>
      );
  }
}

/** A remark of one line that says why, and the button. */
export function RemarkForm({
  action,
  busy,
  error,
  submit,
}: {
  action: ReactNode;
  busy: boolean;
  error: unknown;
  submit: (remark: string) => void;
}) {
  const t = useT();
  const [remark, setRemark] = useState('');
  return (
    <form
      className="flex max-w-xl flex-col gap-3"
      onSubmit={(event: FormEvent) => {
        event.preventDefault();
        submit(remark.trim());
      }}
    >
      <Field
        label={t('flags.remark')}
        required
        maxLength={500}
        value={remark}
        onChange={(event) => setRemark(event.target.value)}
      />
      {error !== undefined && <Problem error={error} />}
      <div>
        <Button type="submit" look="quiet" disabled={busy || remark.trim() === ''}>
          {action}
        </Button>
      </div>
    </form>
  );
}
