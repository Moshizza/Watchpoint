import { useInfiniteQuery, useQuery } from '@tanstack/react-query';
import { formatDateTime, useCulture, useT } from '@watchpoint/i18n';
import { TabLink, useTabs } from '@watchpoint/operation';
import { useState } from 'react';
import { useParams } from 'react-router';
import { nameText, type VersionDetail } from '../shared/configApi.ts';
import { ConfigPage } from '../shared/ConfigPage.tsx';
import { buttonClass } from '../shared/Dialog.tsx';
import { useShown } from '../shared/shown.tsx';
import { usePermission } from '../shared/usePermission.ts';
import { WaitingUpgrades } from '../integrations/WaitingUpgrades.tsx';
import { ApprovalPanel } from './ApprovalPanel.tsx';
import { draftRoute } from './DraftBar.tsx';
import { draftsListKey } from './DraftPicker.tsx';
import { DiffView, FieldDiff } from './DiffView.tsx';
import { useDrafts } from './DraftProvider.tsx';
import { useUserTimeZone } from './PublishDialog.tsx';

/** `/config/drafts`: the caller's drafts and, for approvers, the drafts awaiting approval (UIF §5.5). */
export function DraftsPage() {
  const t = useT('app');
  const { culture } = useCulture();
  const { api, draftId, select } = useDrafts();
  const approve = usePermission('config.approve');
  const list = useQuery({ queryKey: draftsListKey, queryFn: () => api.listDrafts() });
  return (
    <ConfigPage path="/config/drafts" title={t('config.sections.drafts')} error={list.error ?? undefined}>
      <ul data-testid="drafts-list" className="flex flex-col gap-1">
        {(list.data?.items ?? []).map((item) => (
          <li key={item.id} className="flex items-center gap-2">
            <TabLink to={draftRoute(item.id)}>{nameText(item.name, culture)}</TabLink>
            <span className="text-xs text-wp-text-muted">{t(`config.drafts.status.${item.status}`)}</span>
            {item.id === draftId || item.status !== 'open' ? null : (
              <button
                type="button"
                className={buttonClass}
                onClick={() => {
                  select(item.id);
                }}
              >
                {t('config.drafts.makeActive')}
              </button>
            )}
          </li>
        ))}
      </ul>
      {approve.allowed ? <ApprovalPanel /> : null}
      {approve.allowed ? <WaitingUpgrades /> : null}
    </ConfigPage>
  );
}

/** `/config/drafts/:draftId`: the diff of a draft, editable when it is the active one (UIF §5.3). */
export function DraftPage() {
  const t = useT('app');
  const { culture } = useCulture();
  const params = useParams();
  const id = params['draftId'] ?? '';
  const { api, draft: active, select } = useDrafts();
  const other = useQuery({
    queryKey: ['config', 'draftView', id],
    queryFn: () => api.getDraft(id),
    enabled: active?.id !== id,
  });
  const draft = active?.id === id ? active : other.data;
  return (
    <ConfigPage
      path={`/config/drafts/${id}`}
      title={draft === undefined ? t('config.sections.drafts') : nameText(draft.name, culture)}
      error={active?.id === id ? undefined : (other.error ?? undefined)}
      toolbar={
        draft !== undefined && active?.id !== id && draft.status === 'open' ? (
          <button
            type="button"
            className={buttonClass}
            onClick={() => {
              select(id);
            }}
          >
            {t('config.drafts.makeActive')}
          </button>
        ) : undefined
      }
    >
      {draft === undefined ? null : <DiffView draft={draft} readOnly={active?.id !== id} />}
    </ConfigPage>
  );
}

/** `/config/versions`: the published versions (UIF §5.7). */
export function VersionsPage() {
  const t = useT('app');
  const { culture } = useCulture();
  const timeZone = useUserTimeZone();
  const { api } = useDrafts();
  const { currentPath } = useTabs();
  // The editors' History link narrows the list to one object.
  const search = new URLSearchParams(currentPath.split('?')[1] ?? '');
  const filter = {
    ...(search.get('type') === null ? {} : { type: search.get('type') ?? '' }),
    ...(search.get('objectId') === null ? {} : { objectId: search.get('objectId') ?? '' }),
  };
  const list = useInfiniteQuery({
    queryKey: ['config', 'versions', 'list', filter],
    initialPageParam: '',
    queryFn: ({ pageParam }) => api.listVersions({ ...filter, ...(pageParam === '' ? {} : { cursor: pageParam }) }),
    getNextPageParam: (last) => last.nextCursor ?? undefined,
  });
  return (
    <ConfigPage path="/config/versions" title={t('config.sections.versions')} error={list.error ?? undefined}>
      <table data-testid="versions-list" className="w-full text-sm">
        <thead>
          <tr>
            <th scope="col" className="text-start">
              {t('config.versions.version')}
            </th>
            <th scope="col" className="text-start">
              {t('config.versions.when')}
            </th>
            <th scope="col" className="text-start">
              {t('config.versions.author')}
            </th>
            <th scope="col" className="text-start">
              {t('config.versions.comment')}
            </th>
            <th scope="col" className="text-start">
              {t('config.versions.entries')}
            </th>
          </tr>
        </thead>
        <tbody>
          {(list.data?.pages.flatMap((page) => page.items) ?? []).map((version) => (
            <tr key={version.version}>
              <td>
                <TabLink to={`/config/versions/${String(version.version)}`}>{String(version.version)}</TabLink>
              </td>
              <td>{formatDateTime(version.publishedAt, { culture, timeZone, style: 'short' })}</td>
              <td>
                <bdi>{version.authorName ?? version.author}</bdi>
              </td>
              <td>
                <bdi>{version.comment ?? ''}</bdi>
              </td>
              <td>{Object.values(version.summary).reduce((sum, count) => sum + count, 0)}</td>
            </tr>
          ))}
        </tbody>
      </table>
      {list.hasNextPage ? (
        <button
          type="button"
          className={`${buttonClass} self-start`}
          disabled={list.isFetchingNextPage}
          onClick={() => void list.fetchNextPage()}
        >
          {t('datagrid.loadMore')}
        </button>
      ) : null}
    </ConfigPage>
  );
}

/** `/config/versions/:version`: a version's diff and **Roll back**, which opens the inverse draft (UIF §5.7). */
export function VersionPage() {
  const t = useT('app');
  const params = useParams();
  const number = Number(params['version']);
  const { api, typeOf, update, select } = useDrafts();
  const { navigate } = useTabs();
  const detail = useQuery<VersionDetail>({
    queryKey: ['config', 'version', number],
    queryFn: () => api.getVersion(number),
  });
  const shown = useShown(detail.data?.names);
  const [error, setError] = useState<unknown>(undefined);
  const rollback = async () => {
    try {
      setError(undefined);
      const draft = await api.rollback(number);
      update(draft);
      select(draft.id);
      navigate(draftRoute(draft.id));
    } catch (failure) {
      setError(failure);
    }
  };
  return (
    <ConfigPage
      path={`/config/versions/${String(number)}`}
      title={t('config.versions.title', { version: number })}
      error={detail.error ?? error}
      toolbar={
        <button type="button" className={buttonClass} onClick={() => void rollback()}>
          {t('config.versions.rollback')}
        </button>
      }
    >
      {detail.data === undefined ? null : (
        <div data-testid="version-detail" className="flex flex-col gap-3">
          {detail.data.version.comment ? (
            <p>
              <bdi>{detail.data.version.comment}</bdi>
            </p>
          ) : null}
          {detail.data.diff.map((entry) => (
            <section key={`${entry.ref.type}/${entry.ref.id}`} className="rounded border border-wp-border p-2">
              <h2 className="font-medium">
                {t(`config.diff.operation.${entry.operation}`)} ·{' '}
                {typeOf(entry.ref.type) === undefined ? entry.ref.type : t(typeOf(entry.ref.type)?.labelKey ?? '')} ·{' '}
                <bdi>{shown.name(entry.ref.id) ?? entry.ref.id}</bdi>
              </h2>
              <FieldDiff changes={entry.changes} type={entry.ref.type} names={detail.data.names} />
            </section>
          ))}
        </div>
      )}
    </ConfigPage>
  );
}
