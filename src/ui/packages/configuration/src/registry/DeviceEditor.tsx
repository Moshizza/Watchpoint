import { useT } from '@watchpoint/i18n';
import { useMemo, useState } from 'react';
import { useParams } from 'react-router';
import { useDrafts } from '../drafts/DraftProvider.tsx';
import { ObjectEditor } from '../forms/ObjectEditor.tsx';
import { useObjectSave } from '../forms/useDraftObject.ts';
import { PageError } from '../shared/ConfigPage.tsx';
import { buttonClass } from '../shared/Dialog.tsx';
import { useDevicePermission } from '../shared/usePermission.ts';
import { AttributesForm, CustomFieldsForm, GeometryForm, type PendingTexts } from './DeviceValues.tsx';
import { CheckField, LocationField, NameField, TagsField } from './fields.tsx';
import { LinksEditor } from './LinksEditor.tsx';
import { useAttributeSchema, useDeviceRecord, useNameText, useServerRecords } from './queries.ts';
import type { DeviceRecord } from './registryApi.ts';
import { deviceObjectType, registryTypes } from './registryTypes.ts';
import { attributeFields } from './values.ts';

/** Read-only facts owned by the integration (UIF §8): server, native id, vendor name, type. */
function NativeInfo(props: { device: DeviceRecord }) {
  const t = useT('app');
  const text = useNameText();
  const server = useServerRecords().data?.find((candidate) => candidate.id === props.device.serverId);
  const rows: [string, string][] = [
    [
      t('config.registry.columns.server'),
      server === undefined ? props.device.serverId : text(server.displayName) || server.vendorName,
    ],
    [t('config.registry.device.nativeId'), props.device.nativeId],
    [t('config.registry.device.vendorName'), props.device.vendorName],
    [t('config.registry.columns.type'), `${props.device.type.id}@${props.device.type.version}`],
  ];
  return (
    <section aria-label={t('config.registry.device.native')} data-testid="native-info">
      <h2 className="mb-1 font-medium">{t('config.registry.device.native')}</h2>
      <dl className="grid grid-cols-[auto_1fr] gap-x-3 text-sm">
        {rows.map(([label, value]) => (
          <div key={label} className="contents">
            <dt className="text-wp-text-muted">{label}</dt>
            <dd>{value}</dd>
          </div>
        ))}
      </dl>
    </section>
  );
}

/** "Removed from source" with delete / keep (UIF-U-056). */
function OrphanedBanner(props: { device: DeviceRecord; readOnly: boolean }) {
  const t = useT('app');
  const { draft } = useDrafts();
  const save = useObjectSave(registryTypes.device, props.device.id);
  const [kept, setKept] = useState(false);
  const deleted =
    draft?.entries.some(
      (entry) =>
        entry.ref.type === registryTypes.device && entry.ref.id === props.device.id && entry.operation === 'delete',
    ) === true;
  const [error, setError] = useState<unknown>(undefined);
  if (kept) {
    return null;
  }
  return (
    <div role="status" data-testid="orphaned-banner" className="flex flex-wrap items-center gap-2 text-sm">
      <span>{deleted ? t('config.registry.device.orphanedDeleted') : t('config.registry.device.orphaned')}</span>
      {!deleted ? (
        <>
          <button
            type="button"
            className={buttonClass}
            disabled={draft === undefined || props.readOnly}
            onClick={() => {
              setError(undefined);
              void save(undefined, 'delete', props.device.version).catch(setError);
            }}
          >
            {t('config.registry.device.orphanedDelete')}
          </button>
          <button
            type="button"
            className={buttonClass}
            onClick={() => {
              setKept(true);
            }}
          >
            {t('config.registry.device.orphanedKeep')}
          </button>
          {draft === undefined ? <span className="text-wp-text-muted">{t('config.editor.needsDraft')}</span> : null}
        </>
      ) : null}
      {error === undefined ? null : <PageError error={error} />}
    </div>
  );
}

/**
 * `/config/devices/:id` (UIF §8): name, location, tags, enabled, maintenance and the attribute form (the
 * `registry.device` document), its custom fields and geometry, the integration's facts, the links tab; read-only outside the
 * caller's `config.registry.edit` scope (UIF-U-069).
 */
export function DeviceEditor() {
  const t = useT('app');
  const id = useParams()['id'] ?? '';
  const device = useDeviceRecord(id);
  const permission = useDevicePermission('config.registry.edit', id);
  const [tab, setTab] = useState<'details' | 'links'>('details');
  const readOnly = permission.ready && !permission.allowed;
  const record = device.data;
  const schema = useAttributeSchema(record?.type);
  const fields = useMemo(
    () => (record === undefined || schema.data === undefined ? [] : attributeFields(schema.data, record.attributes)),
    [record, schema.data],
  );
  const [pending, setPending] = useState<PendingTexts>({});
  const [pendingFields, setPendingFields] = useState<PendingTexts>({});
  const [pendingGeometry, setPendingGeometry] = useState<PendingTexts>({});
  return (
    <ObjectEditor
      objectType={deviceObjectType}
      id={id}
      title={record?.displayName ?? t('config.registry.types.device')}
      readOnly={readOnly}
      onRevert={() => {
        setPending({});
        setPendingFields({});
        setPendingGeometry({});
      }}
      notice={record?.orphaned === true ? <OrphanedBanner device={record} readOnly={readOnly} /> : null}
      invalid={[pending, pendingFields, pendingGeometry].some((texts) => Object.keys(texts).length > 0)}
      actions={
        <div role="tablist" aria-label={t('config.registry.device.tabs')} className="flex gap-2">
          {(['details', 'links'] as const).map((value) => (
            <button
              key={value}
              type="button"
              role="tab"
              aria-selected={tab === value}
              className={buttonClass}
              onClick={() => {
                setTab(value);
              }}
            >
              {t(`config.registry.device.tab.${value}`)}
            </button>
          ))}
        </div>
      }
    >
      {(parts) => (
        <>
          {readOnly ? (
            <p role="status" data-testid="read-only-scope" className="text-sm">
              {t('config.registry.readOnlyScope')}
            </p>
          ) : null}
          {tab === 'details' ? (
            <div role="tabpanel" className="flex flex-col gap-3">
              <NameField parts={parts} label={t('config.registry.columns.name')} optional />
              <LocationField parts={parts} pointer="/locationId" label={t('config.registry.columns.location')} />
              <TagsField parts={parts} label={t('config.registry.columns.tags')} />
              <CheckField parts={parts} name="enabled" label={t('config.registry.columns.enabled')} fallback />
              <CheckField
                parts={parts}
                name="maintenance"
                label={t('config.registry.columns.maintenance')}
                fallback={false}
              />
              {record === undefined ? null : (
                <>
                  <AttributesForm parts={parts} fields={fields} pending={pending} onPending={setPending} />
                  <CustomFieldsForm
                    parts={parts}
                    target="device"
                    live={record.customFields}
                    pending={pendingFields}
                    onPending={setPendingFields}
                  />
                  <GeometryForm
                    parts={parts}
                    live={record.geometry}
                    pending={pendingGeometry}
                    onPending={setPendingGeometry}
                  />
                  <NativeInfo device={record} />
                </>
              )}
            </div>
          ) : (
            <div role="tabpanel">
              <LinksEditor deviceId={id} readOnly={readOnly} />
            </div>
          )}
        </>
      )}
    </ObjectEditor>
  );
}
