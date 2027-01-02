import { useQuery, useQueryClient } from '@tanstack/react-query';
import { ApiError } from '@watchpoint/api-client';
import { useCulture, useT } from '@watchpoint/i18n';
import { Button, Checkbox, DataGrid, type DataGridColumn } from '@watchpoint/ui';
import { useId, useMemo, useState, type ComponentProps } from 'react';
import { Link } from 'react-router';
import { draftRoute } from '../drafts/DraftBar.tsx';
import { useDrafts } from '../drafts/DraftProvider.tsx';
import { LocationSelect } from '../registry/fields.tsx';
import { registryKeys, useLocationPaths, useLocationRecords, useNameText, useTagRecords } from '../registry/queries.ts';
import { nameText as draftName, type Draft } from '../shared/configApi.ts';
import { PageError } from '../shared/ConfigPage.tsx';
import { Caution } from '../shared/Refusal.tsx';
import { useCodeText } from '../shared/problems.ts';
import { usePermission } from '../shared/usePermission.ts';
import { locationNamed, proposedLocation, reviewItems, subtree, type ReviewItem } from './discovery.ts';
import { LeftOut } from './InventoryStatus.tsx';
import type { ImportOverride, Inventory, Reconciliation } from './integrationsApi.ts';
import { Mark } from './parts.tsx';
import { integrationKeys, useIntegrationsApi } from './queries.ts';
import { useIntegrationTexts } from './texts.ts';

/** What an import did: read back from the server, not assumed. */
export interface ImportSummary {
  requested: number;
  imported: number;
  /** Names of the devices the server did not import. */
  left: string[];
  /** What the registry refused, and why. */
  leftOut: ComponentProps<typeof LeftOut>['leftOut'] | null;
}

/** Most devices one request puts into a draft (CFG §6.1). */
const draftLimit = 500;

/** What went into the draft, and why the others did not. */
interface DraftSummaryText {
  draft: Draft;
  requested: number;
  added: number;
  refused: { name: string; code: string; args: Record<string, unknown> }[];
}

function RowCheck(props: {
  label: string;
  ids: readonly string[];
  selected: ReadonlySet<string>;
  onChange(on: boolean): void;
}) {
  const count = props.ids.filter((id) => props.selected.has(id)).length;
  const all = props.ids.length > 0 && count === props.ids.length;
  return (
    <Checkbox
      aria-label={props.label}
      disabled={props.ids.length === 0}
      checked={all}
      ref={(element) => {
        if (element !== null) {
          element.indeterminate = count > 0 && !all;
        }
      }}
      onChange={(event) => {
        props.onChange(event.target.checked);
      }}
    />
  );
}

/**
 * Review and import of discovered devices (UIF §7.2, step 6): the tree of servers and devices, selection of all, none
 * or a subtree, location and tags for the selection, unknown types flagged, then the import of exactly the selection:
 * at once, or with a draft, which is the only way where devices need approval.
 */
export function DiscoveryReview(props: {
  connectionId: string;
  /** Where devices go without a choice of their own: the connection's location. */
  defaultLocation: string;
  inventory?: Inventory;
  reconciliation?: Reconciliation;
  onImported?(summary: ImportSummary): void;
}) {
  const t = useT('app');
  const texts = useIntegrationTexts();
  const nameText = useNameText();
  const paths = useLocationPaths();
  const locations = useLocationRecords().data;
  const tags = useTagRecords().data;
  const integrations = useIntegrationsApi();
  const queryClient = useQueryClient();
  const edit = usePermission('config.registry.edit');
  const { connectionId, inventory, reconciliation, defaultLocation } = props;
  const discovered = useQuery({
    queryKey: integrationKeys.discovered(connectionId),
    queryFn: () => integrations.discovered(connectionId),
  });
  const [selected, setSelected] = useState<ReadonlySet<string>>(new Set());
  const [overrides, setOverrides] = useState<Readonly<Record<string, ImportOverride>>>({});
  const [location, setLocation] = useState<string | undefined>(undefined);
  const [picked, setPicked] = useState<readonly string[]>([]);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<unknown>(undefined);
  /** The import under way: how many devices, and how many were imported before it (unknown when that could not be read). */
  const [importing, setImporting] = useState<{ total: number; before: number | undefined } | undefined>(undefined);
  const progressId = useId();
  const [summary, setSummary] = useState<ImportSummary | undefined>(undefined);
  const [drafted, setDrafted] = useState<DraftSummaryText | undefined>(undefined);
  const [refusedForApproval, setRefusedForApproval] = useState(false);
  const { culture } = useCulture();
  const codeText = useCodeText();
  const drafts = useDrafts();
  const settings = useQuery({ queryKey: ['config', 'settings'], queryFn: () => drafts.api.settings() });
  // The settings say it beforehand; a refused import says it too, when they changed since.
  const needsApproval = refusedForApproval || settings.data?.approvalRequiredFor.includes('registry.device') === true;

  // Each part of an import is on the list as soon as it is written (REG §8).
  const counts = useQuery({
    queryKey: integrationKeys.discoveredCounts(connectionId),
    queryFn: () => integrations.discoveredCounts(connectionId),
    enabled: importing?.before !== undefined,
    refetchInterval: 1_000,
    gcTime: 0,
  });
  const done =
    importing?.before === undefined || counts.data === undefined
      ? undefined
      : Math.min(importing.total, Math.max(0, counts.data.imported - importing.before));

  // No rows before the list answers: from the inventory alone, every device would show as registered.
  const items = useMemo(
    () => (discovered.data === undefined ? [] : reviewItems(discovered.data, inventory, reconciliation)),
    [discovered.data, inventory, reconciliation],
  );
  const devices = useMemo(
    () => new Map(items.filter((item) => item.kind === 'device').map((item) => [item.nativeId, item])),
    [items],
  );
  const importable = useMemo(
    () => [...devices.values()].filter((item) => item.status === 'importable').map((item) => item.nativeId),
    [devices],
  );
  // Only what is still importable: the list may have changed since the click.
  const chosen = importable.filter((id) => selected.has(id));
  /** The locations that the system suggests, by device: only those that are clear. */
  const suggestions = useMemo(() => {
    const byName = new Map<string, string | undefined>();
    const found = new Map<string, string>();
    for (const { nativeId, suggested } of devices.values()) {
      if (suggested === undefined) {
        continue;
      }
      if (!byName.has(suggested)) {
        byName.set(suggested, locationNamed(suggested, locations ?? []));
      }
      const id = byName.get(suggested);
      if (id !== undefined) {
        found.set(nativeId, id);
      }
    }
    return found;
  }, [devices, locations]);
  const suggestedCount = chosen.filter((id) => suggestions.has(id)).length;
  const unknownCount = items.filter((item) => item.status === 'unknownType').length;

  const columns = useMemo<DataGridColumn<ReviewItem>[]>(() => {
    const tagNames = new Map((tags ?? []).map((tag) => [tag.id, nameText(tag.name)]));
    return [
      {
        id: 'select',
        size: 32,
        enableSorting: false,
        header: '',
        cell: ({ row }) => {
          const ids = subtree(items, items.indexOf(row.original));
          return (
            <RowCheck
              label={t('config.integrations.review.select', { name: row.original.name })}
              ids={ids}
              selected={selected}
              onChange={(on) => {
                setSelected((current) => {
                  const next = new Set(current);
                  for (const id of ids) {
                    if (on) {
                      next.add(id);
                    } else {
                      next.delete(id);
                    }
                  }
                  return next;
                });
              }}
            />
          );
        },
      },
      {
        id: 'name',
        enableSorting: false,
        header: t('config.integrations.review.name'),
        cell: ({ row }) => (
          <span
            style={{ paddingInlineStart: `${row.original.depth * 1.25}rem` }}
            className={row.original.kind === 'server' ? 'font-semibold' : ''}
          >
            {row.original.name}
          </span>
        ),
      },
      // Beside the name: the last columns of a wide table are outside the window.
      {
        id: 'status',
        enableSorting: false,
        header: t('config.integrations.review.status'),
        cell: ({ row }) =>
          row.original.status === 'unknownType' ? (
            <Mark tone="bad" testId={`unknown-${row.original.nativeId}`}>
              {t('config.integrations.review.unknownType')}
            </Mark>
          ) : row.original.kind === 'server' ? null : row.original.status === 'registered' ? (
            <Mark tone="off">{t('config.integrations.review.registered')}</Mark>
          ) : (
            <Mark tone="info">{t('config.integrations.review.new')}</Mark>
          ),
      },
      {
        id: 'type',
        enableSorting: false,
        header: t('config.integrations.review.type'),
        cell: ({ row }) => (row.original.typeId === '' ? '' : texts.typeName(row.original.typeId)),
      },
      {
        id: 'nativeId',
        enableSorting: false,
        header: t('config.integrations.review.nativeId'),
        cell: ({ row }) => (
          <code dir="ltr" className="text-xs">
            {row.original.nativeId}
          </code>
        ),
      },
      {
        id: 'location',
        enableSorting: false,
        header: t('config.integrations.review.location'),
        cell: ({ row }) => {
          if (row.original.kind === 'server' || row.original.status !== 'importable') {
            return '';
          }
          const place = proposedLocation(row.original.nativeId, devices, selected, overrides, defaultLocation);
          const text = place === 'parent' ? t('config.integrations.review.withParent') : (paths.get(place) ?? place);
          const { nativeId, suggested } = row.original;
          const known = suggestions.get(nativeId);
          return suggested === undefined || known === place ? (
            text
          ) : (
            <span className="flex flex-col">
              <span>{text}</span>
              <span className="text-wp-text-muted">
                {known === undefined
                  ? t('config.integrations.review.suggestedUnknown', { place: suggested })
                  : t('config.integrations.review.suggested', { place: paths.get(known) ?? suggested })}
              </span>
            </span>
          );
        },
      },
      {
        id: 'tags',
        enableSorting: false,
        header: t('config.integrations.review.tags'),
        cell: ({ row }) =>
          (overrides[row.original.nativeId]?.tags ?? []).map((id) => tagNames.get(id) ?? id).join(', '),
      },
    ];
    // eslint-disable-next-line react-hooks/exhaustive-deps -- `nameText` follows the culture, as `t` does
  }, [t, texts, items, devices, selected, overrides, defaultLocation, paths, tags, suggestions]);

  const override = (patch: ImportOverride) => {
    setOverrides((current) => {
      const next = { ...current };
      for (const id of chosen) {
        next[id] = { ...next[id], ...patch };
      }
      return next;
    });
  };
  const request = () => ({
    nativeIds: chosen,
    overrides: Object.fromEntries(chosen.flatMap((id) => (overrides[id] === undefined ? [] : [[id, overrides[id]]]))),
    defaultLocation,
  });
  const addToDraft = async () => {
    setBusy(true);
    setError(undefined);
    setSummary(undefined);
    setDrafted(undefined);
    try {
      const target = drafts.draft ?? (await drafts.create(t('config.integrations.review.draftName')));
      const done = await drafts.api.addDiscovered(target, { connectionId, ...request() });
      drafts.update(done.draft);
      // What did not go in stays selected, to be corrected.
      const refused = new Set(done.refused.map((item) => item.nativeId));
      setSelected(new Set(chosen.filter((id) => refused.has(id))));
      setDrafted({
        draft: done.draft,
        requested: chosen.length,
        added: done.added,
        refused: done.refused.map((item) => ({ ...item, name: devices.get(item.nativeId)?.name ?? item.nativeId })),
      });
    } catch (failure) {
      setError(failure);
      // Somebody else changed the draft: the next click sends its new version.
      await drafts.reload();
    } finally {
      setBusy(false);
    }
  };
  /** The list as the server has it now, and the summary of what was asked for. */
  const readBack = async (asked: readonly string[], leftOut: ImportSummary['leftOut']) => {
    const after = new Map((await integrations.discovered(connectionId)).map((record) => [record.nativeId, record]));
    const left = asked.filter((id) => {
      const record = after.get(id);
      return record !== undefined && record.status !== 'imported';
    });
    queryClient.setQueryData(integrationKeys.discovered(connectionId), [...after.values()]);
    await Promise.all([
      queryClient.invalidateQueries({ queryKey: ['registry', 'devices'] }),
      queryClient.invalidateQueries({ queryKey: registryKeys.servers }),
      queryClient.invalidateQueries({ queryKey: integrationKeys.servers(connectionId) }),
    ]);
    return {
      requested: asked.length,
      imported: asked.length - left.length,
      left: left.map((id) => devices.get(id)?.name ?? id),
      leftOut,
    };
  };
  const run = async () => {
    setBusy(true);
    setError(undefined);
    setSummary(undefined);
    setDrafted(undefined);
    const asked = chosen;
    try {
      // Without it the import goes on, only nobody sees how far it is.
      const before = await integrations.discoveredCounts(connectionId).catch(() => undefined);
      setImporting({ total: asked.length, before: before?.imported });
      const result = await integrations.importDiscovered(connectionId, request());
      const done = await readBack(asked, result.leftOut);
      setSummary(done);
      setSelected(new Set());
      props.onImported?.(done);
    } catch (failure) {
      setError(failure);
      setRefusedForApproval(failure instanceof ApiError && failure.code === 'config.approval.required');
      // What was written before it stays, and is no longer selected: the same click goes on from there.
      const partly = await readBack(asked, null).catch(() => undefined);
      if (partly !== undefined && partly.imported > 0) {
        setSummary({ ...partly, left: [] });
      }
    } finally {
      setImporting(undefined);
      setBusy(false);
    }
  };

  const withDraft = needsApproval || drafts.draftId !== undefined;

  if (discovered.error !== null) {
    return <PageError error={discovered.error} />;
  }
  return (
    <section
      aria-label={t('config.integrations.review.title')}
      className="flex shrink-0 grow flex-col gap-3"
      data-testid="discovery-review"
    >
      <div className="flex flex-wrap items-center gap-2 text-sm">
        <Button
          size="sm"
          onClick={() => {
            setSelected(new Set(importable));
          }}
        >
          {t('config.integrations.review.all')}
        </Button>
        <Button
          size="sm"
          onClick={() => {
            setSelected(new Set());
          }}
        >
          {t('config.integrations.review.none')}
        </Button>
        <span data-testid="review-count">
          {t('config.integrations.review.selected', { count: chosen.length, total: importable.length })}
        </span>
        {unknownCount === 0 ? null : (
          <Caution>{t('config.integrations.review.unknownCount', { count: unknownCount })}</Caution>
        )}
      </div>
      {/* A list of its own height: in a low window the page scrolls, and the list keeps some rows. */}
      <div className="min-h-0 shrink-0 grow basis-80">
        <DataGrid
          data={items}
          columns={columns}
          isLoading={discovered.isLoading}
          getRowId={(item) => `${item.kind}:${item.nativeId}`}
        />
      </div>
      <fieldset disabled={chosen.length === 0} className="flex flex-wrap items-end gap-4 text-sm">
        <legend className="font-semibold">{t('config.integrations.review.forSelection')}</legend>
        <div className="flex items-end gap-2">
          <LocationSelect
            value={location}
            empty={t('config.integrations.review.pickLocation')}
            label={t('config.integrations.review.location')}
            onChange={setLocation}
          />
          <Button
            size="sm"
            disabled={location === undefined}
            onClick={() => {
              if (location !== undefined) {
                override({ locationId: location });
              }
            }}
          >
            {t('config.integrations.review.setLocation')}
          </Button>
          {suggestions.size === 0 ? null : (
            <Button
              size="sm"
              disabled={suggestedCount === 0}
              onClick={() => {
                setOverrides((current) => {
                  const next = { ...current };
                  for (const id of chosen) {
                    const locationId = suggestions.get(id);
                    if (locationId !== undefined) {
                      next[id] = { ...next[id], locationId };
                    }
                  }
                  return next;
                });
              }}
            >
              {t('config.integrations.review.useSuggested', { count: suggestedCount })}
            </Button>
          )}
        </div>
        <div className="flex flex-wrap items-end gap-2">
          {(tags ?? []).map((tag) => (
            <Checkbox
              key={tag.id}
              checked={picked.includes(tag.id)}
              onChange={(event) => {
                setPicked(event.target.checked ? [...picked, tag.id] : picked.filter((id) => id !== tag.id));
              }}
            >
              {nameText(tag.name)}
            </Checkbox>
          ))}
          <Button
            size="sm"
            onClick={() => {
              override({ tags: [...picked] });
            }}
          >
            {t('config.integrations.review.setTags')}
          </Button>
        </div>
      </fieldset>
      {importing === undefined ? null : (
        <div className="flex flex-col gap-1 text-sm" data-testid="import-progress">
          <span id={progressId}>
            {t('config.integrations.review.importing', { done: done ?? 0, total: importing.total })}
          </span>
          <progress
            aria-labelledby={progressId}
            className="w-full"
            max={importing.total}
            {...(done === undefined ? {} : { value: done })}
          />
        </div>
      )}
      {error === undefined ? null : <PageError error={error} />}
      {summary === undefined ? null : (
        <div role="status" className="text-sm" data-testid="import-summary">
          <p className="font-semibold">
            {t('config.integrations.review.imported', { count: summary.imported, requested: summary.requested })}
          </p>
          {error === undefined ? null : <p>{t('config.integrations.review.goOn')}</p>}
          {summary.leftOut != null ? (
            <LeftOut leftOut={summary.leftOut} packageId={undefined} testId="import-left-out" />
          ) : summary.left.length === 0 ? null : (
            <Caution>
              {t('config.integrations.review.notImported', {
                names: summary.left.slice(0, 20).join(', '),
                count: summary.left.length,
              })}
            </Caution>
          )}
        </div>
      )}
      {drafted === undefined ? null : (
        <div role="status" className="text-sm" data-testid="draft-summary">
          <p className="font-semibold">
            {t('config.integrations.review.inDraft', {
              count: drafted.added,
              requested: drafted.requested,
              draft: draftName(drafted.draft.name, culture),
            })}{' '}
            <Link to={draftRoute(drafted.draft.id)} className="underline">
              {t('config.integrations.review.openDraft')}
            </Link>
          </p>
          {drafted.refused.length === 0 ? null : (
            <>
              <Caution>{t('config.integrations.review.notInDraft', { count: drafted.refused.length })}</Caution>
              <ul className="max-h-40 list-disc overflow-auto ps-5">
                {drafted.refused.map((item) => (
                  <li key={item.name + item.code}>
                    {item.name}: {codeText(item.code, item.args)}
                  </li>
                ))}
              </ul>
            </>
          )}
        </div>
      )}
      <div className="flex flex-wrap items-center justify-end gap-2">
        {edit.ready && !edit.allowed ? (
          <span className="text-sm text-wp-text-muted">{t('config.integrations.review.needsRegistry')}</span>
        ) : needsApproval ? (
          <span className="text-sm text-wp-text-muted">{t('config.integrations.review.needsApproval')}</span>
        ) : null}
        {withDraft && chosen.length > draftLimit ? (
          <Caution>{t('config.integrations.review.tooMany', { max: draftLimit })}</Caution>
        ) : null}
        {withDraft ? (
          <Button
            variant={needsApproval ? 'primary' : 'secondary'}
            disabled={
              chosen.length === 0 ||
              chosen.length > draftLimit ||
              busy ||
              !edit.allowed ||
              // The active draft is not there yet: without it a second one would be made.
              (drafts.draftId !== undefined && drafts.draft === undefined)
            }
            onClick={() => void addToDraft()}
          >
            {t('config.integrations.review.addToDraft', { count: chosen.length })}
          </Button>
        ) : null}
        {needsApproval ? null : (
          <Button variant="primary" disabled={chosen.length === 0 || busy || !edit.allowed} onClick={() => void run()}>
            {t('config.integrations.review.import', { count: chosen.length })}
          </Button>
        )}
      </div>
    </section>
  );
}
