import { useQuery, useQueryClient } from '@tanstack/react-query';
import { useT } from '@watchpoint/i18n';
import { type FormEvent, useState } from 'react';
import { result } from '../api.ts';
import { useFormat } from '../shared/format.ts';
import { Button, Confirm, Done, Field, Problem, useAction } from '../shared/forms.tsx';
import { Loading, Title } from '../shared/Frame.tsx';
import { useApi } from '../shared/session.tsx';
import { More, Row, Table, usePages } from '../shared/Table.tsx';

/** Programs that bring orders, such as the ERP. A token is shown once. */
export function Programs() {
  const t = useT();
  const api = useApi();
  const format = useFormat();
  const queries = useQueryClient();
  const [name, setName] = useState('');
  const [token, setToken] = useState<string>();
  const { busy, error, run } = useAction();
  const programs = useQuery({
    queryKey: ['programs'],
    queryFn: () => result(api.client.GET('/api/v1/service-accounts')),
  });
  const submit = (event: FormEvent) => {
    event.preventDefault();
    setToken(undefined);
    void run(async () => {
      const added = await result(api.client.POST('/api/v1/service-accounts', { body: { name: name.trim() } }));
      setToken(added.token ?? undefined);
      setName('');
      await queries.invalidateQueries({ queryKey: ['programs'] });
    });
  };
  return (
    <>
      <Title>{t('programs.title')}</Title>
      <p>{t('programs.text')}</p>
      {token !== undefined && (
        <Done>
          {t('programs.token')}{' '}
          <span dir="ltr" className="font-mono break-all select-all">
            {token}
          </span>
        </Done>
      )}
      {(error ?? programs.error) && <Problem error={error ?? programs.error} />}
      <form className="flex max-w-xl flex-wrap items-end gap-3" onSubmit={submit}>
        <div className="grow">
          <Field
            label={t('sites.name')}
            required
            maxLength={200}
            value={name}
            onChange={(event) => setName(event.target.value)}
          />
        </div>
        <Button type="submit" disabled={busy}>
          {t('programs.add')}
        </Button>
      </form>
      {programs.isPending ? (
        <Loading />
      ) : (
        <Table label={t('programs.title')} columns={[t('sites.name'), t('programs.createdAt'), t('requests.state')]}>
          {(programs.data ?? []).map((program) => (
            <Row
              key={program.id}
              cells={[
                <bdi key="name">{program.name}</bdi>,
                format.time(program.createdAt),
                program.disabled ? (
                  t('programs.ended')
                ) : (
                  <Confirm
                    key="end"
                    action={t('programs.end', { name: program.name })}
                    text={t('programs.endText')}
                    yes={t('programs.endYes')}
                    disabled={busy}
                    onYes={() =>
                      void run(async () => {
                        await result(
                          api.client.DELETE('/api/v1/service-accounts/{id}', { params: { path: { id: program.id } } }),
                        );
                        await queries.invalidateQueries({ queryKey: ['programs'] });
                      })
                    }
                  />
                ),
              ]}
            />
          ))}
        </Table>
      )}
    </>
  );
}

/** Who did what, the newest first. Nobody can change it. */
export function Audit() {
  const t = useT();
  const api = useApi();
  const format = useFormat();
  const audit = usePages(
    ['audit'],
    (before: number | undefined) =>
      result(api.client.GET('/api/v1/audit', { params: { query: before === undefined ? {} : { before } } })),
    (last) => last.id,
  );
  return (
    <>
      <Title>{t('audit.title')}</Title>
      {audit.error !== null && <Problem error={audit.error} />}
      {audit.isPending ? (
        <Loading />
      ) : (
        <Table
          label={t('audit.title')}
          columns={[t('audit.at'), t('audit.who'), t('audit.what'), t('audit.organisation'), t('audit.details')]}
        >
          {(audit.data?.pages.flat() ?? []).map((line) => (
            <Row
              key={line.id}
              cells={[
                format.time(line.at),
                line.actorId === null ? t('audit.portal') : <bdi key="who">{line.actorName ?? line.actorId}</bdi>,
                t(`audit.actions.${line.action}`),
                <bdi key="organisation">{line.organisationName}</bdi>,
                <span key="details" dir="ltr" className="font-mono text-sm break-all">
                  {line.details === '{}' ? '' : line.details}
                </span>,
              ]}
            />
          ))}
        </Table>
      )}
      <More pages={audit} />
    </>
  );
}
