import { useQueryClient } from '@tanstack/react-query';
import { useT } from '@watchpoint/i18n';
import { type FormEvent, useState } from 'react';
import { Link, useParams } from 'react-router';
import { result } from '../api.ts';
import { Badge } from '../shared/Badge.tsx';
import { useFormat } from '../shared/format.ts';
import { Button, Done, Field, Problem, useAction } from '../shared/forms.tsx';
import { Loading, Title } from '../shared/Frame.tsx';
import { useApi } from '../shared/session.tsx';
import { More, Row, Table, usePages } from '../shared/Table.tsx';

/** Every licence that was issued, the newest first (LPT-U-066). */
export function Licences() {
  const t = useT();
  const api = useApi();
  const format = useFormat();
  const licences = usePages(
    ['licences', 'all'],
    (from: { after: string; version: number } | undefined) =>
      result(api.client.GET('/api/v1/licences', { params: { query: { newest: true, ...from } } })),
    (last) => ({ after: last.licenceId, version: last.version }),
  );
  const lines = licences.data?.pages.flat() ?? [];
  return (
    <>
      <Title>{t('licences.title')}</Title>
      {licences.error !== null && <Problem error={licences.error} />}
      {licences.isPending ? (
        <Loading />
      ) : lines.length === 0 ? (
        licences.error === null && <p>{t('licences.none')}</p>
      ) : (
        <Table
          label={t('licences.title')}
          columns={[
            t('licence.number'),
            t('licence.version'),
            t('sites.site'),
            t('sites.customer'),
            t('licence.issuedAt'),
            t('requests.state'),
          ]}
        >
          {lines.map((line) => (
            <Row
              key={`${line.licenceId} ${line.version}`}
              cells={[
                <span key="number" dir="ltr">
                  {line.licenceId}
                </span>,
                format.number(line.version),
                <Link key="site" to={`/sites/${encodeURIComponent(line.installationId)}`} className="underline">
                  <bdi>{line.siteName}</bdi>
                </Link>,
                <bdi key="customer">{line.customerName}</bdi>,
                format.time(line.issuedAt),
                line.revokedAt === null ? (
                  <Badge key="state" look="plain">
                    {t('licences.issued')}
                  </Badge>
                ) : (
                  <Badge key="state" look="bad">
                    {t('licence.state.revoked')}
                  </Badge>
                ),
              ]}
            />
          ))}
        </Table>
      )}
      <More pages={licences} />
    </>
  );
}

/** Takes a licence back with all its versions. A page of its own, so nobody does it by one click. */
export function Revoke() {
  const t = useT();
  const api = useApi();
  const queries = useQueryClient();
  const { number = '' } = useParams();
  const [reason, setReason] = useState('');
  const [done, setDone] = useState(false);
  const { busy, error, run } = useAction();
  const submit = (event: FormEvent) => {
    event.preventDefault();
    void run(async () => {
      await result(
        api.client.POST('/api/v1/licences/{id}/revoke', {
          params: { path: { id: number } },
          body: { reason: reason.trim() },
        }),
      );
      setDone(true);
      await Promise.all(['licences', 'sites'].map((key) => queries.invalidateQueries({ queryKey: [key] })));
    });
  };
  return (
    <>
      <Title>{t('revoke.title', { number })}</Title>
      {done ? (
        <Done>{t('revoke.done')}</Done>
      ) : (
        <form className="flex max-w-xl flex-col gap-4" onSubmit={submit}>
          <p>{t('revoke.text')}</p>
          <Field
            label={t('revoke.reason')}
            required
            maxLength={500}
            value={reason}
            onChange={(event) => setReason(event.target.value)}
          />
          {error !== undefined && <Problem error={error} />}
          <div>
            <Button type="submit" look="danger" disabled={busy || reason.trim() === ''}>
              {t('revoke.do')}
            </Button>
          </div>
        </form>
      )}
    </>
  );
}
