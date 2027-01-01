import { keepPreviousData, useInfiniteQuery } from '@tanstack/react-query';
import { formatDateTime, useCulture, useT } from '@watchpoint/i18n';
import { TabLink } from '@watchpoint/operation';
import { Button, Card, Field, Select, Table } from '@watchpoint/ui';
import { useId, useState } from 'react';
import { useUserTimeZone } from '../drafts/PublishDialog.tsx';
import { PageError } from '../shared/ConfigPage.tsx';
import { usePermissionCatalogue, usePermissionText, usersKeys, useUserNames } from './queries.ts';
import { ConstraintChips, useScopeText } from './RightsEditor.tsx';
import { beyondGiverKinds, grantSource, useUsersApi, type BeyondGiverItem, type BeyondGiverKind } from './usersApi.ts';

/** Why the giver could not give a grant now (RGT §10 denial reasons, §10.1), with a text of their own. */
const reasons = [
  'giver_disabled',
  'self_change',
  'rights_edit_required',
  'permission_not_held',
  'schedule_not_held',
  'scope_wider',
  'constraints_weaker',
];

/**
 * The grants that go beyond what their giver has now (UIF §10, RGT §10.1), closed until asked for: it reads the grants of
 * everybody. It only shows them: such a grant is not wrong, and is changed in the rights of the user who has it.
 */
export function BeyondGiverSection() {
  const t = useT('app');
  const [open, setOpen] = useState(false);
  const id = useId();
  return (
    <section className="flex flex-col gap-2 text-sm" data-testid="beyond-giver">
      <div>
        <Button
          size="sm"
          aria-expanded={open}
          aria-controls={id}
          onClick={() => {
            setOpen(!open);
          }}
        >
          {t('config.users.beyondGiver.title')}
        </Button>
      </div>
      <div id={id} hidden={!open}>
        {open ? <BeyondGiverList /> : null}
      </div>
    </section>
  );
}

function BeyondGiverList() {
  const t = useT('app');
  const api = useUsersApi();
  const [kind, setKind] = useState<BeyondGiverKind>('beyondGiver');
  const list = useInfiniteQuery({
    queryKey: [...usersKeys.users, 'beyond-giver', kind],
    initialPageParam: '',
    queryFn: ({ pageParam }) => api.beyondGiver(kind, pageParam),
    getNextPageParam: (last) => last.nextCursor ?? undefined,
    // The numbers of all kinds stay while another kind is read; its rows are only shown once they are its own.
    placeholderData: keepPreviousData,
    staleTime: 0,
  });
  const totals = list.data?.pages.at(-1)?.totals;
  const items = list.data === undefined || list.isPlaceholderData ? undefined : list.data.pages.flatMap((p) => p.items);
  return (
    <Card>
      <p className="text-wp-text-muted">{t('config.users.beyondGiver.explanation')}</p>
      <Field label={t('config.users.beyondGiver.show')}>
        <Select
          size="sm"
          value={kind}
          onChange={(event) => {
            setKind(event.target.value as BeyondGiverKind);
          }}
        >
          {beyondGiverKinds.map((name) => (
            <option key={name} value={name}>
              {totals === undefined
                ? t(`config.users.beyondGiver.kinds.${name}`)
                : t('config.users.beyondGiver.counted', {
                    kind: t(`config.users.beyondGiver.kinds.${name}`),
                    count: totals[name],
                  })}
            </option>
          ))}
        </Select>
      </Field>
      {list.error === null ? null : <PageError error={list.error} />}
      <p role="status" data-testid="beyond-giver-shown">
        {items === undefined
          ? ''
          : items.length === 0
            ? t('config.users.beyondGiver.none')
            : t('config.users.beyondGiver.shown', { shown: items.length, count: totals?.[kind] ?? items.length })}
      </p>
      {items === undefined || items.length === 0 ? null : <BeyondGiverTable kind={kind} items={items} />}
      {items !== undefined && list.hasNextPage ? (
        <div>
          <Button size="sm" disabled={list.isFetchingNextPage} onClick={() => void list.fetchNextPage()}>
            {t('config.users.beyondGiver.loadMore')}
          </Button>
        </div>
      ) : null}
    </Card>
  );
}

function BeyondGiverTable(props: { kind: BeyondGiverKind; items: readonly BeyondGiverItem[] }) {
  const t = useT('app');
  const { culture } = useCulture();
  const timeZone = useUserTimeZone();
  const userName = useUserNames();
  const text = usePermissionText();
  const catalogue = usePermissionCatalogue().data;
  const scopeText = useScopeText();
  const why = ({ reason, grant }: BeyondGiverItem) => {
    if (reason !== null) {
      return reasons.includes(reason) ? t(`config.users.beyondGiver.reasons.${reason}`) : reason;
    }
    if (props.kind === 'giverGone') {
      return t('config.users.beyondGiver.reasons.giverGone');
    }
    const source = grantSource(grant);
    return source.kind === 'directoryMapping'
      ? t('config.users.rights.directoryMapping', { group: source.groupDn })
      : t('config.users.beyondGiver.reasons.noGiver');
  };
  return (
    <Table data-testid="beyond-giver-grid">
      <caption className="sr-only">{t(`config.users.beyondGiver.kinds.${props.kind}`)}</caption>
      <thead>
        <tr>
          {['user', 'grant', 'giver', 'givenAt', 'reason'].map((column) => (
            <th key={column} scope="col">
              {t(`config.users.beyondGiver.columns.${column}`)}
            </th>
          ))}
        </tr>
      </thead>
      <tbody>
        {props.items.map((item, index) => (
          <tr key={item.grant.id ?? index} data-testid={`beyond-giver-${item.grant.id ?? String(index)}`}>
            <td className="align-top">
              <TabLink to={`/config/users/${encodeURIComponent(item.user)}?tab=rights`}>
                <bdi>{userName(item.user)}</bdi>
              </TabLink>
            </td>
            <td className="align-top">
              <div className="flex flex-wrap items-center gap-2">
                <span>
                  {text.label(catalogue?.find((p) => p.code === item.grant.permission) ?? item.grant.permission)}
                </span>
                <span className="text-wp-text-muted">{scopeText(item.grant.scope)}</span>
                {item.grant.schedule === null ? null : (
                  <span>{t('config.users.rights.scheduled', { calendar: item.grant.schedule })}</span>
                )}
                <ConstraintChips constraints={item.grant.constraints} />
              </div>
            </td>
            <td className="align-top">
              {item.giver === null ? t('config.users.beyondGiver.service') : <bdi>{userName(item.giver)}</bdi>}
            </td>
            <td className="align-top">
              {item.grant.createdAt === null || item.grant.createdAt === undefined
                ? ''
                : formatDateTime(item.grant.createdAt, { culture, timeZone, style: 'short' })}
            </td>
            <td className="align-top">{why(item)}</td>
          </tr>
        ))}
      </tbody>
    </Table>
  );
}
