import { useT } from '@watchpoint/i18n';
import { useOperation } from '@watchpoint/operation';
import { useMemo, useRef, useState } from 'react';
import { buttonClass, Dialog, primaryButtonClass } from '../shared/Dialog.tsx';
import { bulkLimit, useBulkEntries, type BulkChange, type BulkOutcome } from './bulk.ts';
import { useLocationPaths, useNameText, useTagRecords } from './queries.ts';
import { registryApi, type DeviceRecord } from './registryApi.ts';
import { deviceDocument, devicePatch, registrySchemas, registryTypes } from './registryTypes.ts';

const inputClass = 'rounded border border-wp-border bg-wp-surface px-2 py-1 text-sm';

/** What the bulk edit sets: unset members keep each device's value. */
export interface BulkEdit {
  locationId?: string;
  tagsAdd: string[];
  tagsRemove: string[];
  enabled?: boolean;
  maintenance?: boolean;
  /** One attribute common to all selected devices (UIF-U-063). */
  attribute?: { key: string; value: string };
}

/** Whether the device documents carry attributes (CFG §5); until then the attribute row is hidden. */
export const attributesWritable = 'attributes' in registrySchemas.device.properties;

/** Attribute keys every selected device has (the only ones bulk edit offers, UIF-U-063). */
export function commonAttributes(devices: readonly DeviceRecord[]): string[] {
  const [first, ...rest] = devices;
  if (first === undefined) {
    return [];
  }
  return Object.keys(first.attributes)
    .filter((key) => rest.every((device) => key in device.attributes))
    .sort();
}

/** The new document of a device under a bulk edit, or undefined when nothing changes. */
export function editedDocument(device: DeviceRecord, edit: BulkEdit): Record<string, unknown> | undefined {
  const before = deviceDocument(device);
  const tags = new Set(device.tags);
  edit.tagsAdd.forEach((tag) => tags.add(tag));
  edit.tagsRemove.forEach((tag) => tags.delete(tag));
  const after: Record<string, unknown> = {
    ...before,
    ...(edit.locationId === undefined ? {} : { locationId: edit.locationId }),
    tags: [...tags],
    ...(edit.enabled === undefined ? {} : { enabled: edit.enabled }),
    ...(edit.maintenance === undefined ? {} : { maintenance: edit.maintenance }),
  };
  if (edit.attribute !== undefined && attributesWritable) {
    after['attributes'] = { ...device.attributes, [edit.attribute.key]: edit.attribute.value };
  }
  return JSON.stringify(after) === JSON.stringify(before) ? undefined : after;
}

/** The edit without one member (back to "keep as is"). */
function without<K extends keyof BulkEdit>(edit: BulkEdit, key: K): BulkEdit {
  const copy = { ...edit };
  Reflect.deleteProperty(copy, key);
  return copy;
}

function Toggle(props: {
  id: string;
  label: string;
  value: boolean | undefined;
  onChange(v: boolean | undefined): void;
}) {
  const t = useT('app');
  return (
    <label className="flex items-center justify-between gap-2 text-sm">
      {props.label}
      <select
        id={props.id}
        className={inputClass}
        value={props.value === undefined ? '' : String(props.value)}
        onChange={(event) => {
          props.onChange(event.target.value === '' ? undefined : event.target.value === 'true');
        }}
      >
        <option value="">{t('config.registry.bulk.keep')}</option>
        <option value="true">{t('config.registry.bulk.on')}</option>
        <option value="false">{t('config.registry.bulk.off')}</option>
      </select>
    </label>
  );
}

function TagChoice(props: { label: string; value: string[]; onChange(v: string[]): void }) {
  const tags = useTagRecords().data ?? [];
  const text = useNameText();
  return (
    <label className="flex items-center justify-between gap-2 text-sm">
      {props.label}
      <select
        multiple
        className={inputClass}
        value={props.value}
        onChange={(event) => {
          props.onChange([...event.target.selectedOptions].map((option) => option.value));
        }}
      >
        {tags.map((tag) => (
          <option key={tag.id} value={tag.id}>
            {text(tag.name)}
          </option>
        ))}
      </select>
    </label>
  );
}

/**
 * Bulk edit of N selected devices (UIF §8, ≤ 5,000): location, tags added/removed, enabled, maintenance, one common
 * attribute; a preview count of the devices that change; one entry per device in the active draft, or quick edits
 * (hidden drafts when approval is required) with progress.
 */
export function BulkEditDialog(props: { devices: readonly DeviceRecord[]; onClose(): void }) {
  const t = useT('app');
  const { api } = useOperation();
  const paths = useLocationPaths();
  const bulk = useBulkEntries();
  const [edit, setEdit] = useState<BulkEdit>({ tagsAdd: [], tagsRemove: [] });
  const [progress, setProgress] = useState<{ done: number; total: number } | undefined>(undefined);
  const [outcome, setOutcome] = useState<BulkOutcome | undefined>(undefined);
  const abort = useRef<AbortController | undefined>(undefined);
  const tooMany = props.devices.length > bulkLimit;
  const common = useMemo(() => commonAttributes(props.devices), [props.devices]);
  const changes = useMemo<BulkChange[]>(
    () =>
      tooMany
        ? []
        : props.devices.flatMap((device) => {
            const content = editedDocument(device, edit);
            return content === undefined
              ? []
              : [
                  {
                    ref: { type: registryTypes.device, id: device.id },
                    operation: 'update' as const,
                    baseVersion: device.version,
                    content,
                  },
                ];
          }),
    [props.devices, edit, tooMany],
  );
  const versions = useMemo(() => new Map(props.devices.map((d) => [d.id, d.version])), [props.devices]);
  const running = progress !== undefined && outcome === undefined;

  const apply = async () => {
    abort.current = new AbortController();
    setOutcome(undefined);
    const quickEdit = (change: BulkChange) =>
      registryApi(api).patchDevice(change.ref.id, devicePatch(change.content ?? {}), versions.get(change.ref.id) ?? 0);
    const result = await bulk.run(
      changes,
      quickEdit,
      (done, total) => {
        setProgress({ done, total });
      },
      abort.current.signal,
    );
    setOutcome(result);
  };

  return (
    <Dialog
      title={t('config.registry.bulk.title', { count: props.devices.length })}
      onClose={props.onClose}
      testId="bulk-edit"
      footer={
        <>
          {running ? (
            <button type="button" className={buttonClass} onClick={() => abort.current?.abort()}>
              {t('config.registry.bulk.cancel')}
            </button>
          ) : (
            <button type="button" className={buttonClass} onClick={props.onClose}>
              {t('config.registry.bulk.close')}
            </button>
          )}
          <button
            type="button"
            className={primaryButtonClass}
            disabled={tooMany || changes.length === 0 || running || outcome !== undefined}
            onClick={() => void apply()}
          >
            {bulk.inDraft ? t('config.registry.bulk.applyDraft') : t('config.registry.bulk.applyNow')}
          </button>
        </>
      }
    >
      {tooMany ? (
        <p role="alert" data-testid="bulk-limit">
          {t('config.registry.bulk.tooMany', { limit: bulkLimit, count: props.devices.length })}
        </p>
      ) : null}
      <fieldset disabled={running || tooMany} className="flex flex-col gap-2">
        <label className="flex items-center justify-between gap-2 text-sm">
          {t('config.registry.columns.location')}
          <select
            className={inputClass}
            value={edit.locationId ?? ''}
            onChange={(event) => {
              const rest = without(edit, 'locationId');
              setEdit(event.target.value === '' ? rest : { ...rest, locationId: event.target.value });
            }}
          >
            <option value="">{t('config.registry.bulk.keep')}</option>
            {[...paths.entries()].map(([id, path]) => (
              <option key={id} value={id}>
                {path}
              </option>
            ))}
          </select>
        </label>
        <TagChoice
          label={t('config.registry.bulk.tagsAdd')}
          value={edit.tagsAdd}
          onChange={(tagsAdd) => {
            setEdit({ ...edit, tagsAdd });
          }}
        />
        <TagChoice
          label={t('config.registry.bulk.tagsRemove')}
          value={edit.tagsRemove}
          onChange={(tagsRemove) => {
            setEdit({ ...edit, tagsRemove });
          }}
        />
        <Toggle
          id="bulk-enabled"
          label={t('config.registry.columns.enabled')}
          value={edit.enabled}
          onChange={(enabled) => {
            const rest = without(edit, 'enabled');
            setEdit(enabled === undefined ? rest : { ...rest, enabled });
          }}
        />
        <Toggle
          id="bulk-maintenance"
          label={t('config.registry.columns.maintenance')}
          value={edit.maintenance}
          onChange={(maintenance) => {
            const rest = without(edit, 'maintenance');
            setEdit(maintenance === undefined ? rest : { ...rest, maintenance });
          }}
        />
        {attributesWritable ? (
          <div className="flex items-center justify-between gap-2 text-sm">
            <label className="flex items-center gap-1">
              {t('config.registry.bulk.attribute')}
              <select
                data-testid="bulk-attribute"
                className={inputClass}
                value={edit.attribute?.key ?? ''}
                onChange={(event) => {
                  const rest = without(edit, 'attribute');
                  setEdit(
                    event.target.value === '' ? rest : { ...rest, attribute: { key: event.target.value, value: '' } },
                  );
                }}
              >
                <option value="">{t('config.registry.bulk.keep')}</option>
                {common.map((key) => (
                  <option key={key} value={key}>
                    {key}
                  </option>
                ))}
              </select>
            </label>
            {edit.attribute === undefined ? null : (
              <input
                aria-label={t('config.registry.bulk.attributeValue')}
                className={inputClass}
                value={edit.attribute.value}
                onChange={(event) => {
                  setEdit({ ...edit, attribute: { key: edit.attribute?.key ?? '', value: event.target.value } });
                }}
              />
            )}
          </div>
        ) : null}
      </fieldset>
      <p data-testid="bulk-preview" className="text-sm">
        {t('config.registry.bulk.preview', { count: changes.length })}
      </p>
      {progress === undefined ? null : (
        <div className="flex flex-col gap-1 text-sm">
          <progress aria-label={t('config.registry.bulk.progress')} max={progress.total} value={progress.done} />
          <span data-testid="bulk-progress">
            {t('config.registry.bulk.progressText', { done: progress.done, total: progress.total })}
          </span>
        </div>
      )}
      {outcome === undefined ? null : (
        <p role="status" data-testid="bulk-outcome" className="text-sm">
          {t('config.registry.bulk.outcome', {
            done: outcome.done,
            failed: outcome.failed.length,
            approval: outcome.awaitingApproval,
          })}
        </p>
      )}
    </Dialog>
  );
}
