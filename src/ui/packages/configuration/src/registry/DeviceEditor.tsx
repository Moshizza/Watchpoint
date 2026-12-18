import { useT } from '@watchpoint/i18n';
import { useState } from 'react';
import { useParams } from 'react-router';
import { useDrafts } from '../drafts/DraftProvider.tsx';
import { ObjectEditor } from '../forms/ObjectEditor.tsx';
import { useObjectSave } from '../forms/useDraftObject.ts';
import { PageError } from '../shared/ConfigPage.tsx';
import { buttonClass } from '../shared/Dialog.tsx';
import { useDevicePermission } from '../shared/usePermission.ts';
import { CheckField, LocationField, NameField, TagsField } from './fields.tsx';
import { LinksEditor } from './LinksEditor.tsx';
import { useDeviceRecord, useServerRecords, useNameText } from './queries.ts';
import type { DeviceRecord, RegistryValue } from './registryApi.ts';
import { deviceObjectType, registryTypes } from './registryTypes.ts';

const valueText = (value: RegistryValue): string =>
  value === null ? '' : typeof value === 'object' ? JSON.stringify(value) : String(value);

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

/** Values the configuration documents do not carry yet (attributes, custom fields, geometry): shown read-only. */
function Values(props: { title: string; testId: string; values: Record<string, RegistryValue> }) {
  const t = useT('app');
  const entries = Object.entries(props.values);
  return (
    <section aria-label={props.title} data-testid={props.testId}>
      <h2 className="mb-1 font-medium">{props.title}</h2>
      {entries.length === 0 ? (
        <p className="text-sm text-wp-text-muted">{t('config.registry.device.noValues')}</p>
      ) : (
        <dl className="grid grid-cols-[auto_1fr] gap-x-3 text-sm">
          {entries.map(([key, value]) => (
            <div key={key} className="contents">
              <dt className="text-wp-text-muted">{key}</dt>
              <dd>{valueText(value)}</dd>
            </div>
          ))}
        </dl>
      )}
    </section>
  );
}

/** "Removed from source" with delete / keep (UIF-U-056). */
function OrphanedBanner(props: { device: DeviceRecord; readOnly: boolean }) {
  const t = useT('app');
  const { draft } = useDrafts();
  const save = useObjectSave(registryTypes.device, props.device.id);
  const [kept, setKept] = useState(false);
  const [state, setState] = useState<'idle' | 'deleted'>('idle');
  const [error, setError] = useState<unknown>(undefined);
  if (kept) {
    return null;
  }
  return (
    <div role="status" data-testid="orphaned-banner" className="flex flex-wrap items-center gap-2 text-sm">
      <span>
        {state === 'deleted' ? t('config.registry.device.orphanedDeleted') : t('config.registry.device.orphaned')}
      </span>
      {state === 'idle' ? (
        <>
          <button
            type="button"
            className={buttonClass}
            disabled={draft === undefined || props.readOnly}
            onClick={() => {
              setError(undefined);
              void save(undefined, 'delete', props.device.version).then(() => {
                setState('deleted');
              }, setError);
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
 * `/config/devices/:id` (UIF §8): name, location, tags, enabled, maintenance (the `registry.device` document), the
 * integration's read-only facts, attributes, custom fields and geometry, the links tab; read-only outside the caller's
 * `config.registry.edit` scope (UIF-U-069).
 */
export function DeviceEditor() {
  const t = useT('app');
  const id = useParams()['id'] ?? '';
  const device = useDeviceRecord(id);
  const permission = useDevicePermission('config.registry.edit', id);
  const [tab, setTab] = useState<'details' | 'links'>('details');
  const readOnly = permission.ready && !permission.allowed;
  const record = device.data;
  return (
    <ObjectEditor
      objectType={deviceObjectType}
      id={id}
      title={record?.displayName ?? t('config.registry.types.device')}
      readOnly={readOnly}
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
          {record?.orphaned === true ? <OrphanedBanner device={record} readOnly={readOnly} /> : null}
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
                  <Values
                    title={t('config.registry.device.attributes')}
                    testId="attributes"
                    values={record.attributes}
                  />
                  <Values
                    title={t('config.registry.device.customFields')}
                    testId="custom-fields"
                    values={record.customFields}
                  />
                  <Values
                    title={t('config.registry.device.geometry')}
                    testId="geometry"
                    values={record.geometry === null ? {} : { [record.geometry.type]: record.geometry.coordinates }}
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
