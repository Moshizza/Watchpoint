import { CustomFieldsForm, type PendingTexts } from './DeviceValues.tsx';
import { useQueryClient } from '@tanstack/react-query';
import { useT } from '@watchpoint/i18n';
import { TabLink, useTabs } from '@watchpoint/operation';
import { useEffect, useMemo, useRef, useState, type DragEvent } from 'react';
import { useParams } from 'react-router';
import { DraftLabel } from '../drafts/DraftMark.tsx';
import { useDrafts } from '../drafts/DraftProvider.tsx';
import { ObjectEditor, type EditorParts } from '../forms/ObjectEditor.tsx';
import { ConfigPage, PageError } from '../shared/ConfigPage.tsx';
import { buttonClass, Dialog, primaryButtonClass } from '../shared/Dialog.tsx';
import { usePermission } from '../shared/usePermission.ts';
import { useBulkEntries, type BulkChange } from './bulk.ts';
import { Field, LocationField, NameField, fieldClass, setMember } from './fields.tsx';
import { registryKeys, useLocationRecords, useNameText, useRegistryApi } from './queries.ts';
import type { LocationRecord } from './registryApi.ts';
import { deviceDocument, locationDocument, locationKinds, locationObjectType, registryTypes } from './registryTypes.ts';

/** A location with its children, for the tree. */
export interface LocationNode {
  location: LocationRecord;
  children: LocationNode[];
}

/** Builds the location tree (roots first, siblings by sort order then name). */
export function buildTree(locations: readonly LocationRecord[], text: (l: LocationRecord) => string): LocationNode[] {
  const nodes = new Map(locations.map((location) => [location.id, { location, children: [] as LocationNode[] }]));
  const roots: LocationNode[] = [];
  for (const node of nodes.values()) {
    const parent = node.location.parentId === null ? undefined : nodes.get(node.location.parentId);
    (parent?.children ?? roots).push(node);
  }
  const order = (list: LocationNode[]) => {
    list.sort(
      (a, b) => a.location.sortOrder - b.location.sortOrder || text(a.location).localeCompare(text(b.location)),
    );
    list.forEach((node) => {
      order(node.children);
    });
  };
  order(roots);
  return roots;
}

/** Ids of a location and all the locations under it. */
export function subtreeOf(locations: readonly LocationRecord[], id: string): Set<string> {
  const found = new Set([id]);
  let grew = true;
  while (grew) {
    grew = false;
    for (const location of locations) {
      if (location.parentId !== null && found.has(location.parentId) && !found.has(location.id)) {
        found.add(location.id);
        grew = true;
      }
    }
  }
  return found;
}

const dragType = 'application/x-watchpoint-location';

interface PendingMove {
  location: LocationRecord;
  target: LocationRecord | undefined;
  sublocations: number;
  devices: { count: number; more: boolean };
}

/** Tree rows: drag a location onto another to move it (keyboard: the editor's parent field). */
function TreeRows(props: {
  nodes: LocationNode[];
  depth: number;
  selected: string | undefined;
  onSelect(id: string): void;
  onDrop(source: string, target: string | undefined): void;
  draggable: boolean;
}) {
  const text = useNameText();
  const [over, setOver] = useState<string | undefined>(undefined);
  return (
    <>
      {props.nodes.map((node) => {
        const { location } = node;
        const drop = (event: DragEvent) => {
          event.preventDefault();
          setOver(undefined);
          const source = event.dataTransfer.getData(dragType);
          if (source !== '') {
            props.onDrop(source, location.id);
          }
        };
        return (
          <li key={location.id} data-selected={props.selected === location.id ? 'true' : undefined}>
            <button
              type="button"
              data-testid={`location-${location.id}`}
              data-drop-target={over === location.id ? 'true' : undefined}
              aria-pressed={props.selected === location.id}
              draggable={props.draggable}
              onDragStart={(event) => {
                event.dataTransfer.setData(dragType, location.id);
                event.dataTransfer.effectAllowed = 'move';
              }}
              onDragOver={(event) => {
                event.preventDefault();
                setOver(location.id);
              }}
              onDragLeave={() => {
                setOver(undefined);
              }}
              onDrop={drop}
              onClick={() => {
                props.onSelect(location.id);
              }}
              className="flex w-full items-center gap-2 rounded px-1 py-0.5 text-start data-[drop-target=true]:bg-wp-surface-raised"
              style={{ paddingInlineStart: `${props.depth * 16}px` }}
            >
              <DraftLabel objectRef={{ type: registryTypes.location, id: location.id }}>
                {text(location.name)}
              </DraftLabel>
            </button>
            {node.children.length === 0 ? null : (
              <ul>
                <TreeRows {...props} nodes={node.children} depth={props.depth + 1} />
              </ul>
            )}
          </li>
        );
      })}
    </>
  );
}

/**
 * `/config/locations` (UIF §8): the location tree; drag-and-drop moves a location (subtree included; confirmation with
 * the number of sub-locations and devices when the subtree holds devices); create, open, delete (blocked while not
 * empty, with the fix "move contents to parent"). Changes are entries of the active draft.
 */
export function LocationsPage() {
  const t = useT('app');
  const text = useNameText();
  const registry = useRegistryApi();
  const { draft, api, update } = useDrafts();
  const { navigate } = useTabs();
  const queryClient = useQueryClient();
  const bulk = useBulkEntries();
  const canEdit = usePermission('config.registry.edit').allowed;
  const locations = useLocationRecords();
  const list = useMemo(() => locations.data ?? [], [locations.data]);
  const tree = useMemo(() => buildTree(list, (l) => text(l.name)), [list, text]);
  const [selected, setSelected] = useState<string | undefined>(undefined);
  const [move, setMove] = useState<PendingMove | undefined>(undefined);
  const [blocked, setBlocked] = useState<
    { location: LocationRecord; children: number; devices: { count: number; more: boolean } } | undefined
  >(undefined);
  const [error, setError] = useState<unknown>(undefined);
  const editable = canEdit && draft !== undefined;
  const byId = useMemo(() => new Map(list.map((location) => [location.id, location])), [list]);

  const entry = async (location: LocationRecord, content: Record<string, unknown> | undefined) => {
    if (draft === undefined) {
      return;
    }
    const result = await api.setEntry(draft, {
      ref: { type: registryTypes.location, id: location.id },
      operation: content === undefined ? 'delete' : 'update',
      baseVersion: location.version,
      ...(content === undefined ? {} : { content }),
    });
    update(result.draft);
    await queryClient.invalidateQueries({ queryKey: registryKeys.locations });
  };

  const moved = (location: LocationRecord, target: LocationRecord | undefined) => {
    const content = locationDocument(location);
    if (target === undefined) {
      Reflect.deleteProperty(content, 'parentId');
    } else {
      content['parentId'] = target.id;
    }
    return content;
  };

  const onDrop = (source: string, targetId: string | undefined) => {
    const location = byId.get(source);
    const target = targetId === undefined ? undefined : byId.get(targetId);
    if (location === undefined || !editable) {
      return;
    }
    const subtree = subtreeOf(list, location.id);
    if (target !== undefined && subtree.has(target.id)) {
      return; // never under itself
    }
    if ((location.parentId ?? undefined) === target?.id) {
      return;
    }
    void (async () => {
      setError(undefined);
      try {
        const devices = await registry.countDevices({ location: location.id });
        if (devices.count > 0) {
          setMove({ location, target, sublocations: subtree.size - 1, devices });
        } else {
          await entry(location, moved(location, target));
        }
      } catch (failure) {
        setError(failure);
      }
    })();
  };

  const remove = async (location: LocationRecord) => {
    setError(undefined);
    try {
      const children = list.filter((candidate) => candidate.parentId === location.id).length;
      const devices = await registry.countDevices({ location: location.id });
      if (children > 0 || devices.count > 0) {
        setBlocked({ location, children, devices });
        return;
      }
      await entry(location, undefined);
    } catch (failure) {
      setError(failure);
    }
  };

  // Fix "move contents to parent": children and the location's own devices go to its parent, then it is deleted.
  const moveContents = async (location: LocationRecord) => {
    const parent = location.parentId === null ? undefined : byId.get(location.parentId);
    if (parent === undefined) {
      return;
    }
    setError(undefined);
    try {
      const own = (await registry.allDevices({ location: location.id }, 100_000)).filter(
        (device) => device.locationId === location.id,
      );
      const changes: BulkChange[] = [
        ...list
          .filter((candidate) => candidate.parentId === location.id)
          .map((child) => ({
            ref: { type: registryTypes.location, id: child.id },
            operation: 'update' as const,
            baseVersion: child.version,
            content: moved(child, parent),
          })),
        ...own.map((device) => ({
          ref: { type: registryTypes.device, id: device.id },
          operation: 'update' as const,
          baseVersion: device.version,
          content: { ...deviceDocument(device), locationId: parent.id },
        })),
        {
          ref: { type: registryTypes.location, id: location.id },
          operation: 'delete' as const,
          baseVersion: location.version,
        },
      ];
      const outcome = await bulk.run(changes, undefined, () => undefined);
      if (outcome.failed.length > 0) {
        setError(outcome.failed[0]?.error);
      }
      setBlocked(undefined);
    } catch (failure) {
      setError(failure);
    }
  };

  const chosen = selected === undefined ? undefined : byId.get(selected);
  return (
    <ConfigPage
      path="/config/locations"
      title={t('config.sections.locations')}
      error={locations.error}
      toolbar={
        canEdit ? (
          <>
            <button
              type="button"
              className={buttonClass}
              disabled={draft === undefined}
              onClick={() => {
                navigate(
                  `/config/locations/${crypto.randomUUID()}?new=1${selected === undefined ? '' : `&parent=${selected}`}`,
                );
              }}
            >
              {t('config.registry.locations.new')}
            </button>
            <button
              type="button"
              className={buttonClass}
              disabled={chosen === undefined || draft === undefined}
              onClick={() => {
                if (chosen !== undefined) {
                  void remove(chosen);
                }
              }}
            >
              {t('config.registry.locations.delete')}
            </button>
          </>
        ) : null
      }
    >
      {canEdit && draft === undefined ? (
        <p className="text-sm text-wp-text-muted">{t('config.editor.needsDraft')}</p>
      ) : null}
      {error === undefined ? null : <PageError error={error} />}
      {chosen === undefined ? null : (
        <p className="text-sm">
          <TabLink to={`/config/locations/${chosen.id}`}>
            {t('config.registry.locations.open', { name: text(chosen.name) })}
          </TabLink>
        </p>
      )}
      <ul aria-label={t('config.sections.locations')} data-testid="locations-tree" className="text-sm">
        <TreeRows
          nodes={tree}
          depth={0}
          selected={selected}
          onSelect={setSelected}
          onDrop={onDrop}
          draggable={editable}
        />
      </ul>
      {move === undefined ? null : (
        <Dialog
          title={t('config.registry.locations.moveTitle')}
          onClose={() => {
            setMove(undefined);
          }}
          testId="move-confirm"
          footer={
            <>
              <button
                type="button"
                className={buttonClass}
                onClick={() => {
                  setMove(undefined);
                }}
              >
                {t('config.registry.bulk.cancel')}
              </button>
              <button
                type="button"
                className={primaryButtonClass}
                onClick={() => {
                  const pending = move;
                  setMove(undefined);
                  void entry(pending.location, moved(pending.location, pending.target)).catch(setError);
                }}
              >
                {t('config.registry.locations.moveConfirm')}
              </button>
            </>
          }
        >
          <p data-testid="move-count">
            {t('config.registry.locations.moveText', {
              name: text(move.location.name),
              target: move.target === undefined ? t('config.registry.locations.root') : text(move.target.name),
              sublocations: move.sublocations,
              devices: move.devices.count,
              more: move.devices.more ? 'more' : 'exact',
            })}
          </p>
        </Dialog>
      )}
      {blocked === undefined ? null : (
        <div role="alert" data-testid="delete-blocked" className="flex flex-wrap items-center gap-2 text-sm">
          <span>
            {t('config.registry.locations.notEmpty', {
              name: text(blocked.location.name),
              children: blocked.children,
              devices: blocked.devices.count,
              more: blocked.devices.more ? 'more' : 'exact',
            })}
          </span>
          {blocked.location.parentId === null ? null : (
            <button type="button" className={buttonClass} onClick={() => void moveContents(blocked.location)}>
              {t('config.registry.locations.moveContents')}
            </button>
          )}
        </div>
      )}
    </ConfigPage>
  );
}

/** Puts the `?parent=` of a new location into its document once. */
function InitialParent(props: { parts: EditorParts; parent: string | undefined }) {
  const done = useRef(false);
  const { parts, parent } = props;
  useEffect(() => {
    if (!done.current && parent !== undefined && parts.value['parentId'] === undefined) {
      done.current = true;
      parts.setValue({ ...parts.value, parentId: parent, kind: 'room' });
    }
  }, [parts, parent]);
  return null;
}

/** IANA time zones the runtime knows. */
const timeZones = (): string[] =>
  typeof Intl.supportedValuesOf === 'function' ? Intl.supportedValuesOf('timeZone') : ['UTC'];

/**
 * `/config/locations/:id` (UIF §8): name, parent (never itself or below), kind, time zone (IANA), address. A new location
 * (`?new=1&parent=`) is saved as a `create` entry.
 */
export function LocationEditor() {
  const t = useT('app');
  const id = useParams()['id'] ?? '';
  const { currentPath } = useTabs();
  const search = new URLSearchParams(currentPath.split('?')[1] ?? '');
  const isNew = search.get('new') === '1';
  const list = useLocationRecords().data ?? [];
  const below = subtreeOf(list, id);
  const zones = useMemo(() => timeZones(), []);
  const [pending, setPending] = useState<PendingTexts>({});
  return (
    <ObjectEditor
      objectType={locationObjectType}
      id={id}
      title={t('config.registry.types.location')}
      isNew={isNew}
      invalid={Object.keys(pending).length > 0}
      onRevert={() => {
        setPending({});
      }}
    >
      {(parts) => (
        <div className="flex flex-col gap-3">
          {isNew ? <InitialParent parts={parts} parent={search.get('parent') ?? undefined} /> : null}
          <NameField parts={parts} label={t('config.registry.columns.name')} />
          <LocationField
            parts={parts}
            pointer="/parentId"
            label={t('config.registry.locations.parent')}
            empty={t('config.registry.locations.root')}
            exclude={(candidate) => below.has(candidate)}
          />
          <Field label={t('config.registry.locations.kind')} pointer="/kind" parts={parts}>
            {(fieldId) => (
              <select
                id={fieldId}
                className={fieldClass}
                value={(parts.value['kind'] as string | undefined) ?? ''}
                onChange={(event) => {
                  setMember(parts, 'kind', event.target.value);
                }}
              >
                <option value="">{t('config.registry.locations.kindNone')}</option>
                {locationKinds.map((kind) => (
                  <option key={kind} value={kind}>
                    {t(`config.registry.locations.kinds.${kind}`)}
                  </option>
                ))}
              </select>
            )}
          </Field>
          <Field label={t('config.registry.locations.timeZone')} pointer="/timeZone" parts={parts}>
            {(fieldId) => (
              <select
                id={fieldId}
                className={fieldClass}
                value={(parts.value['timeZone'] as string | undefined) ?? ''}
                onChange={(event) => {
                  setMember(parts, 'timeZone', event.target.value);
                }}
              >
                <option value="">{t('config.registry.locations.timeZoneInherit')}</option>
                {zones.map((zone) => (
                  <option key={zone} value={zone}>
                    {zone}
                  </option>
                ))}
              </select>
            )}
          </Field>
          <Field label={t('config.registry.locations.address')} pointer="/address" parts={parts}>
            {(fieldId) => (
              <textarea
                id={fieldId}
                className={fieldClass}
                rows={2}
                value={(parts.value['address'] as string | undefined) ?? ''}
                onChange={(event) => {
                  setMember(parts, 'address', event.target.value);
                }}
              />
            )}
          </Field>
          <CustomFieldsForm
            parts={parts}
            target="location"
            live={list.find((location) => location.id === id)?.customFields}
            pending={pending}
            onPending={setPending}
          />
        </div>
      )}
    </ObjectEditor>
  );
}
