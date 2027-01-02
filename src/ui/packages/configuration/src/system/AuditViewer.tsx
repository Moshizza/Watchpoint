import { useInfiniteQuery, useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { formatDateTime, getI18n, useCulture, useT } from '@watchpoint/i18n';
import { TabLink } from '@watchpoint/operation';
import {
  BareButton,
  Button,
  Checkbox,
  DataGrid,
  type DataGridColumn,
  DateTimeInput,
  Field,
  ListBox,
  Select,
  TextInput,
} from '@watchpoint/ui';
import { ShieldAlert, ShieldCheck, ShieldQuestion } from 'lucide-react';
import { useMemo, useState, type ReactNode } from 'react';
import { useSearchParams } from 'react-router';
import { FieldDiff } from '../drafts/DiffView.tsx';
import { useUserTimeZone } from '../drafts/PublishDialog.tsx';
import { saveFile } from '../registry/ImportExportDialog.tsx';
import type { DiffChange } from '../shared/configApi.ts';
import { ConfigPage, PageError } from '../shared/ConfigPage.tsx';
import { configPermissions } from '../shared/routes.ts';
import { usePermission } from '../shared/usePermission.ts';
import { useAllUsers } from '../users/queries.ts';
import {
  auditFamilies,
  auditOutcomes,
  auditSeverities,
  useSystemApi,
  type AuditEntry,
  type AuditFilter,
  type AuditOutcome,
  type AuditSeverity,
  type VerificationReport,
} from './systemApi.ts';
import type { Page } from '../users/usersApi.ts';

const auditKey = ['system', 'audit'] as const;
const verificationKey = ['system', 'audit', 'verification'] as const;
const day = 24 * 3_600_000;

/** The configuration route of an audited object, when it has one. */
export function objectRoute(type: string, id: string | null): string | undefined {
  if (id === null) {
    return undefined;
  }
  const routes: Record<string, string> = {
    user: '/config/users',
    'identity.user': '/config/users',
    group: '/config/groups',
    'user.group': '/config/groups',
    device: '/config/devices',
    'registry.device': '/config/devices',
    location: '/config/locations',
    'registry.location': '/config/locations',
    tag: '/config/tags',
    'registry.tag': '/config/tags',
    'registry.customField': '/config/custom-fields',
  };
  const base = routes[type];
  return base === undefined ? undefined : `${base}/${encodeURIComponent(id)}`;
}

const isChange = (value: unknown): value is DiffChange =>
  typeof value === 'object' && value !== null && typeof (value as { path?: unknown }).path === 'string';

/**
 * The field changes a detail document carries, when it carries any: a `diff` or `changes` list of
 * `{ path, before, after }`, or a `before` / `after` pair of objects (compared field by field).
 */
export function detailChanges(details: unknown): DiffChange[] | undefined {
  if (typeof details !== 'object' || details === null || Array.isArray(details)) {
    return undefined;
  }
  const record = details as Record<string, unknown>;
  for (const key of ['diff', 'changes']) {
    const list = record[key];
    if (Array.isArray(list) && list.length > 0 && list.every(isChange)) {
      return list;
    }
  }
  const { before, after } = record;
  const isObject = (value: unknown): value is Record<string, unknown> =>
    typeof value === 'object' && value !== null && !Array.isArray(value);
  if (isObject(before) && isObject(after)) {
    const keys = [...new Set([...Object.keys(before), ...Object.keys(after)])].sort();
    return keys
      .filter((key) => JSON.stringify(before[key]) !== JSON.stringify(after[key]))
      .map((key) => ({ path: `/${key}`, before: before[key], after: after[key] }));
  }
  return undefined;
}

/** A JSON value as a collapsible tree (keys and scalar values, LTR code). */
export function JsonTree(props: { value: unknown; name?: string }): ReactNode {
  const { value, name } = props;
  const label = name === undefined ? null : <span className="font-mono text-wp-text-muted">{name}: </span>;
  if (typeof value === 'object' && value !== null) {
    const entries = Array.isArray(value)
      ? value.map((item, index) => [String(index), item] as const)
      : Object.entries(value as Record<string, unknown>);
    return (
      <details open className="ms-3">
        <summary>
          {label}
          <span className="text-wp-text-muted">{Array.isArray(value) ? `[${entries.length}]` : '{…}'}</span>
        </summary>
        <ul>
          {entries.map(([key, item]) => (
            <li key={key}>
              <JsonTree value={item} name={key} />
            </li>
          ))}
        </ul>
      </details>
    );
  }
  return (
    <div className="ms-3 wrap-anywhere">
      {label}
      <code dir="ltr">{JSON.stringify(value)}</code>
    </div>
  );
}

/** Texts by the parts of an action: most have two (`rights.changed`), some more (`notifications.push.registered`). */
interface ActionTexts {
  [part: string]: string | ActionTexts;
}

const actionsOf = (texts: string | ActionTexts | undefined, prefix: string): string[] =>
  typeof texts === 'string'
    ? [prefix]
    : Object.entries(texts ?? {}).flatMap(([part, child]) => actionsOf(child, `${prefix}.${part}`));

/** The action catalogue as a prefix tree: families of `audit.action.*` and their actions (translation catalogue). */
function useActionTree(): { family: string; actions: string[] }[] {
  const { culture } = useCulture();
  return useMemo(() => {
    const i18n = getI18n();
    const bundle = (i18n.getResourceBundle(culture, 'app') ?? i18n.getResourceBundle('en', 'app')) as
      { audit?: { action?: Record<string, ActionTexts> } } | undefined;
    const catalogue = bundle?.audit?.action ?? {};
    const families = [...new Set([...auditFamilies, ...Object.keys(catalogue)])];
    return families.map((family) => ({
      family,
      actions: actionsOf(catalogue[family], family),
    }));
  }, [culture]);
}

function ActionTree(props: { selected: string[]; onChange(selected: string[]): void }) {
  const t = useT('app');
  const tree = useActionTree();
  const has = (prefix: string) => props.selected.includes(prefix);
  const toggle = (prefix: string, on: boolean, clear: readonly string[] = []) => {
    const rest = props.selected.filter((item) => item !== prefix && !clear.includes(item));
    props.onChange(on ? [...rest, prefix] : rest);
  };
  return (
    <details className="text-sm" data-testid="action-tree">
      <summary>
        {t('config.audit.filters.actions')}
        {props.selected.length === 0 ? null : ` (${String(props.selected.length)})`}
      </summary>
      <ul>
        {tree.map(({ family, actions }) => (
          <li key={family}>
            <Checkbox
              checked={has(family)}
              onChange={(event) => {
                toggle(family, event.target.checked, actions);
              }}
            >
              {t(`config.audit.family.${family}`)}
            </Checkbox>
            {actions.length === 0 ? null : (
              <ul className="ms-5">
                {actions.map((action) => (
                  <li key={action}>
                    <Checkbox
                      disabled={has(family)}
                      checked={has(action) || has(family)}
                      onChange={(event) => {
                        toggle(action, event.target.checked);
                      }}
                    >
                      {t(`audit.action.${action}`)}
                    </Checkbox>
                  </li>
                ))}
              </ul>
            )}
          </li>
        ))}
      </ul>
    </details>
  );
}

/** The last 24 hours, with the actor and object of the page's query (`?actor=&objectType=&objectId=`). */
export const defaultFilter = (search: URLSearchParams = new URLSearchParams()): AuditFilter => {
  const now = Date.now();
  const actor = search.getAll('actor');
  const objectType = search.get('objectType');
  const objectId = search.get('objectId');
  return {
    from: new Date(now - day).toISOString(),
    to: new Date(now).toISOString(),
    ...(actor.length === 0 ? {} : { actor }),
    ...(objectType === null ? {} : { objectType }),
    ...(objectId === null ? {} : { objectId }),
  };
};

function Filters(props: { initial: AuditFilter; onApply(filter: AuditFilter): void }) {
  const t = useT('app');
  const timeZone = useUserTimeZone();
  const users = useAllUsers().data ?? [];
  const [filter, setFilter] = useState(props.initial);
  const set = (patch: Partial<AuditFilter>) => {
    setFilter((current) => ({ ...current, ...patch }));
  };
  const text = (key: 'objectType' | 'objectId' | 'text' | 'correlationId', label: string) => (
    <Field label={label}>
      <TextInput
        size="sm"
        value={filter[key] ?? ''}
        onChange={(event) => {
          set({ [key]: event.target.value });
        }}
      />
    </Field>
  );
  return (
    <form
      className="flex flex-wrap items-end gap-3 text-sm"
      data-testid="audit-filters"
      onSubmit={(event) => {
        event.preventDefault();
        props.onApply(filter);
      }}
    >
      <Field label={t('config.audit.filters.from')}>
        <DateTimeInput
          value={filter.from}
          timeZone={timeZone}
          onChange={(value) => {
            set({ from: value.toISOString() });
          }}
        />
      </Field>
      <Field label={t('config.audit.filters.to')}>
        <DateTimeInput
          value={filter.to}
          timeZone={timeZone}
          onChange={(value) => {
            set({ to: value.toISOString() });
          }}
        />
      </Field>
      <Field label={t('config.audit.filters.actor')}>
        <ListBox
          rows={3}
          value={filter.actor ?? []}
          onChange={(event) => {
            set({ actor: Array.from(event.target.selectedOptions, (option) => option.value) });
          }}
        >
          {users.map((user) => (
            <option key={user.id} value={user.id}>
              {user.displayName}
            </option>
          ))}
        </ListBox>
      </Field>
      <ActionTree
        selected={filter.action ?? []}
        onChange={(action) => {
          set({ action });
        }}
      />
      {text('objectType', t('config.audit.filters.objectType'))}
      {text('objectId', t('config.audit.filters.objectId'))}
      <Field label={t('config.audit.filters.outcome')}>
        <Select
          size="sm"
          value={filter.outcome ?? ''}
          onChange={(event) => {
            const value = event.target.value;
            setFilter((current) => {
              const next = { ...current };
              delete next.outcome;
              return value === '' ? next : { ...next, outcome: value as AuditOutcome };
            });
          }}
        >
          <option value="">{t('config.audit.filters.any')}</option>
          {auditOutcomes.map((outcome) => (
            <option key={outcome} value={outcome}>
              {t(`config.audit.outcome.${outcome}`)}
            </option>
          ))}
        </Select>
      </Field>
      <Field label={t('config.audit.filters.minSeverity')}>
        <Select
          size="sm"
          value={filter.minSeverity ?? ''}
          onChange={(event) => {
            const value = event.target.value;
            setFilter((current) => {
              const next = { ...current };
              delete next.minSeverity;
              return value === '' ? next : { ...next, minSeverity: value as AuditSeverity };
            });
          }}
        >
          <option value="">{t('config.audit.filters.any')}</option>
          {auditSeverities.map((severity) => (
            <option key={severity} value={severity}>
              {t(`config.audit.severity.${severity}`)}
            </option>
          ))}
        </Select>
      </Field>
      {text('text', t('config.audit.filters.text'))}
      {text('correlationId', t('config.audit.filters.correlationId'))}
      <Button type="submit" variant="primary" size="sm">
        {t('config.audit.filters.apply')}
      </Button>
    </form>
  );
}

/** Text of an entry's action: the server's label, else the catalogue's, else the code. */
function useActionText(): (entry: AuditEntry) => string {
  const t = useT('app');
  return (entry) => {
    // A server that has no words for it answers with the code.
    if (entry.actionLabel !== null && entry.actionLabel !== '' && entry.actionLabel !== entry.action) {
      return entry.actionLabel;
    }
    const text = t(`audit.action.${entry.action}`);
    return text.startsWith('⟦') ? entry.action : text;
  };
}

/** The name of an audited object, else its id, else its kind. */
function useObjectText(): (object: AuditEntry['objects'][number]) => string {
  const t = useT('app');
  return ({ type, id, label, deleted }) =>
    label == null ? (id ?? type) : deleted === true ? t('config.audit.deletedObject', { name: label }) : label;
}

/** The detail drawer: actor, objects with links, reason, details as a JSON tree and their diff when they hold one. */
function AuditDetail(props: { entry: AuditEntry; onClose(): void }) {
  const t = useT('app');
  const system = useSystemApi();
  const { culture } = useCulture();
  const timeZone = useUserTimeZone();
  const actionText = useActionText();
  const objectText = useObjectText();
  const full = useQuery({
    queryKey: [...auditKey, 'entry', props.entry.id],
    queryFn: () => system.auditEntry(props.entry.id),
  });
  const entry = full.data ?? props.entry;
  const changes = detailChanges(entry.details);
  const { actor } = entry;
  return (
    <aside
      aria-label={t('config.audit.detail.title')}
      data-testid="audit-detail"
      className="flex w-96 shrink-0 flex-col gap-3 overflow-auto rounded-lg border border-wp-border bg-wp-surface p-4 text-sm shadow"
    >
      <header className="flex items-center justify-between">
        <h2 className="font-semibold">{actionText(entry)}</h2>
        <Button size="sm" onClick={props.onClose}>
          {t('dialog.close')}
        </Button>
      </header>
      <dl className="grid grid-cols-[auto_1fr] gap-x-3 gap-y-1 [&>dt]:text-wp-text-muted">
        <dt>{t('config.audit.columns.occurredAt')}</dt>
        <dd>{formatDateTime(entry.occurredAt, { culture, timeZone, style: 'medium' })}</dd>
        <dt>{t('config.audit.columns.outcome')}</dt>
        <dd>{t(`config.audit.outcome.${entry.outcome}`)}</dd>
        <dt>{t('config.audit.columns.severity')}</dt>
        <dd>{t(`config.audit.severity.${entry.severity}`)}</dd>
        <dt>{t('config.audit.detail.actor')}</dt>
        <dd data-testid="audit-actor">
          <bdi>{actor.displayName}</bdi>
          {actor.client === null ? null : <span> · {actor.client}</span>}
          {actor.workstation === null ? null : <span> · {actor.workstation}</span>}
          {actor.ipAddress === null ? null : (
            <span dir="ltr">
              {' · '}
              {actor.ipAddress}
            </span>
          )}
          {actor.via === null ? null : <span> · {t('config.audit.detail.via', { via: actor.via })}</span>}
        </dd>
        {entry.reason === null ? null : (
          <>
            <dt>{t('config.audit.detail.reason')}</dt>
            <dd data-testid="audit-reason">{entry.reason}</dd>
          </>
        )}
        {entry.correlationId === null ? null : (
          <>
            <dt>{t('config.audit.filters.correlationId')}</dt>
            <dd>
              <code dir="ltr">{entry.correlationId}</code>
            </dd>
          </>
        )}
      </dl>
      {entry.objects.length === 0 ? null : (
        <section>
          <h3 className="font-semibold">{t('config.audit.detail.objects')}</h3>
          <ul data-testid="audit-objects">
            {entry.objects.map((object, index) => {
              const route = object.deleted === true ? undefined : objectRoute(object.type, object.id);
              const label = objectText(object);
              return (
                <li key={`${object.type}-${object.id ?? String(index)}`}>
                  <span className="text-wp-text-muted">{object.type}: </span>
                  {route === undefined ? <bdi>{label}</bdi> : <TabLink to={route}>{label}</TabLink>}
                </li>
              );
            })}
          </ul>
        </section>
      )}
      {changes === undefined ? null : (
        <section data-testid="audit-diff">
          <h3 className="font-semibold">{t('config.audit.detail.changes')}</h3>
          <FieldDiff changes={changes} />
        </section>
      )}
      {entry.details === null || entry.details === undefined ? null : (
        <section data-testid="json-tree">
          <h3 className="font-semibold">{t('config.audit.detail.details')}</h3>
          <JsonTree value={entry.details} />
        </section>
      )}
    </aside>
  );
}

/** Chain verification status (latest report per chain) and the "verify now" job. */
function VerificationChip() {
  const t = useT('app');
  const system = useSystemApi();
  const queryClient = useQueryClient();
  const { culture } = useCulture();
  const timeZone = useUserTimeZone();
  const reports = useQuery({ queryKey: verificationKey, queryFn: () => system.verification() });
  const verify = useMutation({ mutationFn: () => system.verifyNow() });
  const jobId = verify.data?.jobId;
  const job = useQuery({
    queryKey: ['system', 'jobs', jobId],
    queryFn: async () => {
      const answer = await system.job(jobId ?? '');
      if (answer.status !== 'running') {
        void queryClient.invalidateQueries({ queryKey: verificationKey });
      }
      return answer;
    },
    enabled: jobId !== undefined,
    refetchInterval: (query) =>
      query.state.data === undefined || query.state.data.status === 'running' ? 1000 : false,
  });
  const items: VerificationReport[] = reports.data ?? [];
  const broken = items.filter((report) => !report.valid);
  const latest = items.reduce<string | undefined>(
    (max, report) => (max === undefined || report.at > max ? report.at : max),
    undefined,
  );
  const state = items.length === 0 ? 'unknown' : broken.length > 0 ? 'broken' : 'valid';
  const Icon = state === 'valid' ? ShieldCheck : state === 'broken' ? ShieldAlert : ShieldQuestion;
  const tone =
    state === 'valid'
      ? 'text-wp-state-normal-fg'
      : state === 'broken'
        ? 'text-wp-state-fault-fg'
        : 'text-wp-text-muted';
  const status = job.data?.status ?? (jobId === undefined ? undefined : 'running');
  return (
    <div className="flex items-center gap-2 text-sm">
      <span
        data-testid="verification-chip"
        data-state={state}
        className={`flex items-center gap-1 rounded-chip border border-wp-border bg-wp-surface px-2 py-0.5 font-semibold ${tone}`}
        title={latest === undefined ? undefined : formatDateTime(latest, { culture, timeZone, style: 'short' })}
      >
        <Icon className="h-4 w-4" aria-hidden="true" />
        {t(`config.audit.verification.${state}`, { count: broken.length })}
      </span>
      <Button
        size="sm"
        disabled={verify.isPending || status === 'running'}
        onClick={() => {
          verify.mutate();
        }}
      >
        {t('config.audit.verification.verifyNow')}
      </Button>
      {status === undefined ? null : (
        <span data-testid="verification-job" data-status={status}>
          {t(`config.audit.verification.job.${status}`)}
        </span>
      )}
      {verify.error === null ? null : <PageError error={verify.error} />}
    </div>
  );
}

/**
 * The audit viewer (UIF §11, `admin.audit.view`): filters mapped to `GET /audit` query parameters, a virtualised
 * grid, the detail drawer, chain verification with "verify now", and CSV export.
 */
export function AuditViewer() {
  const t = useT('app');
  const system = useSystemApi();
  const { culture } = useCulture();
  const timeZone = useUserTimeZone();
  const actionText = useActionText();
  const objectText = useObjectText();
  const view = usePermission(configPermissions.auditView).allowed;
  const [search] = useSearchParams();
  const [initial] = useState(() => defaultFilter(search));
  const [filter, setFilter] = useState(initial);
  const [selected, setSelected] = useState<AuditEntry | undefined>(undefined);
  // Beside the filter, which *Apply* replaces; the export follows both.
  const [sort, setSort] = useState<AuditFilter['sort']>(undefined);
  const query = { ...filter, ...(sort === undefined ? {} : { sort }) };
  const pages = useInfiniteQuery({
    queryKey: [...auditKey, query],
    enabled: view,
    initialPageParam: undefined as string | undefined,
    getNextPageParam: (last: Page<AuditEntry>) => last.nextCursor ?? undefined,
    queryFn: ({ pageParam }) => system.audit(query, pageParam),
  });
  const exporting = useMutation({
    mutationFn: async () => {
      const file = await system.exportAudit(query);
      saveFile(file.blob, file.fileName ?? 'audit.csv');
    },
  });
  const entries = useMemo(() => pages.data?.pages.flatMap((page) => page.items) ?? [], [pages.data]);
  const columns = useMemo<DataGridColumn<AuditEntry>[]>(
    () => [
      {
        id: 'occurredAt',
        accessorFn: (entry) => entry.occurredAt,
        header: t('config.audit.columns.occurredAt'),
        cell: ({ row }) => formatDateTime(row.original.occurredAt, { culture, timeZone, style: 'short' }),
      },
      {
        id: 'action',
        header: t('config.audit.columns.action'),
        cell: ({ row }) => (
          <BareButton
            className="text-start underline"
            data-testid={`audit-${String(row.original.id)}`}
            onClick={() => {
              setSelected(row.original);
            }}
          >
            {actionText(row.original)}
          </BareButton>
        ),
      },
      {
        id: 'actor',
        header: t('config.audit.columns.actor'),
        cell: ({ row }) => <bdi>{row.original.actor.displayName}</bdi>,
      },
      {
        id: 'objects',
        header: t('config.audit.columns.objects'),
        cell: ({ row }) => row.original.objects.map(objectText).join(', '),
      },
      {
        id: 'outcome',
        header: t('config.audit.columns.outcome'),
        cell: ({ row }) => t(`config.audit.outcome.${row.original.outcome}`),
      },
      {
        id: 'severity',
        header: t('config.audit.columns.severity'),
        cell: ({ row }) => t(`config.audit.severity.${row.original.severity}`),
      },
    ],
    [t, culture, timeZone, actionText, objectText],
  );
  return (
    <ConfigPage
      path="/config/audit"
      title={t('config.sections.audit')}
      error={pages.error ?? undefined}
      toolbar={
        <div className="flex items-center gap-2">
          <VerificationChip />
          <Button
            size="sm"
            disabled={exporting.isPending}
            onClick={() => {
              exporting.mutate();
            }}
          >
            {t('config.audit.export')}
          </Button>
        </div>
      }
    >
      <Filters initial={initial} onApply={setFilter} />
      {exporting.error === null ? null : <PageError error={exporting.error} />}
      <div className="flex min-h-0 flex-1 gap-2">
        <div className="min-h-64 flex-1" data-testid="audit-grid">
          <DataGrid
            data={entries}
            columns={columns}
            getRowId={(entry) => String(entry.id)}
            onSortingChange={(sorting) => {
              setSort(sorting[0] === undefined ? undefined : sorting[0].desc ? 'desc' : 'asc');
            }}
            hasNextPage={pages.hasNextPage}
            isLoading={pages.isFetching}
            onFetchNextPage={() => void pages.fetchNextPage()}
          />
        </div>
        {selected === undefined ? null : (
          <AuditDetail
            key={selected.id}
            entry={selected}
            onClose={() => {
              setSelected(undefined);
            }}
          />
        )}
      </div>
    </ConfigPage>
  );
}
