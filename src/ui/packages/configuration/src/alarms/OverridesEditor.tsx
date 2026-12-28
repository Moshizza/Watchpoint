import { useQueryClient } from '@tanstack/react-query';
import { useCulture, useT } from '@watchpoint/i18n';
import { useState } from 'react';
import { DraftLabel } from '../drafts/DraftMark.tsx';
import { useDrafts } from '../drafts/DraftProvider.tsx';
import { useDraftObject, useObjectSave } from '../forms/useDraftObject.ts';
import { PageError } from '../shared/ConfigPage.tsx';
import { buttonClass, Dialog, primaryButtonClass } from '../shared/Dialog.tsx';
import { fieldClass } from '../registry/fields.tsx';
import { useLocationPaths, useNameText, useTagRecords } from '../registry/queries.ts';
import type { ProcedureRecord, RuleOverrideRecord, RuleScope } from './alarmApi.ts';
import { DurationField } from './alarmFields.tsx';
import { alarmTypes } from './alarmTypes.ts';
import { alarmKeys, useOverrideRecords } from './queries.ts';
import { DevicePick, LocationsPick, MultiPick, withMember } from './ScopeBuilder.tsx';
import { durationText } from './summary.ts';

type OverrideDocument = Omit<RuleOverrideRecord, 'id' | 'version'>;

/** How specific an override is (ALM §4.3: device > tag > location); the most specific matching one wins. */
export function overrideLevel(appliesTo: RuleScope): 'device' | 'tag' | 'location' | 'none' {
  if ((appliesTo.devices ?? []).length > 0) {
    return 'device';
  }
  if ((appliesTo.tagsAny ?? []).length > 0 || (appliesTo.tagsAll ?? []).length > 0) {
    return 'tag';
  }
  return (appliesTo.locationsSubtree ?? []).length > 0 ? 'location' : 'none';
}

const day = 24 * 3600;

/** Create or change one override (a draft entry of `alarms.override`). */
function OverrideDialog(props: {
  id: string;
  isNew: boolean;
  initial: OverrideDocument;
  baseVersion: number | undefined;
  procedures: readonly ProcedureRecord[];
  onClose(): void;
}) {
  const t = useT('app');
  const text = useNameText();
  const tags = (useTagRecords().data ?? []).map((tag) => ({ id: tag.id, label: text(tag.name) }));
  const save = useObjectSave(alarmTypes.override, props.id);
  const queryClient = useQueryClient();
  const [value, setValue] = useState<OverrideDocument>(props.initial);
  const [error, setError] = useState<unknown>(undefined);
  const [saving, setSaving] = useState(false);
  const scope = value.appliesTo;
  const setScope = (member: 'devices' | 'tagsAny' | 'locationsSubtree') => (values: string[]) => {
    setValue({ ...value, appliesTo: withMember(scope, member, values) });
  };
  const store = async () => {
    setSaving(true);
    setError(undefined);
    try {
      const outcome = await save(
        value as unknown as Record<string, unknown>,
        props.isNew ? 'create' : 'update',
        props.baseVersion,
      );
      if (outcome.kind === 'conflict') {
        setError(new Error(t('config.editor.conflict')));
        return;
      }
      await queryClient.invalidateQueries({ queryKey: alarmKeys.overrides });
      props.onClose();
    } catch (failure) {
      setError(failure);
    } finally {
      setSaving(false);
    }
  };
  const nullableNumber = (raw: string) => (raw === '' ? null : Number(raw));
  return (
    <Dialog
      title={t(props.isNew ? 'config.alarms.overrides.newTitle' : 'config.alarms.overrides.editTitle')}
      onClose={props.onClose}
      testId="override-dialog"
      footer={
        <>
          <button type="button" className={buttonClass} onClick={props.onClose}>
            {t('config.registry.bulk.close')}
          </button>
          <button
            type="button"
            className={primaryButtonClass}
            disabled={overrideLevel(scope) === 'none' || saving}
            onClick={() => void store()}
          >
            {t('config.alarms.overrides.save')}
          </button>
        </>
      }
    >
      <div className="flex flex-col gap-3 text-sm">
        <DevicePick value={scope.devices ?? []} onChange={setScope('devices')} />
        <MultiPick
          legend={t('config.alarms.overrides.tags')}
          options={tags}
          value={scope.tagsAny ?? []}
          onChange={setScope('tagsAny')}
          testId="override-tags"
        />
        <LocationsPick value={scope.locationsSubtree ?? []} onChange={setScope('locationsSubtree')} />
        <label className="flex items-center gap-2">
          {t('config.alarms.overrides.enabled')}
          <select
            className={fieldClass}
            value={value.enabled === undefined || value.enabled === null ? '' : String(value.enabled)}
            onChange={(event) => {
              setValue({ ...value, enabled: event.target.value === '' ? null : event.target.value === 'true' });
            }}
          >
            <option value="">{t('config.alarms.overrides.inherit')}</option>
            <option value="true">{t('config.alarms.overrides.on')}</option>
            <option value="false">{t('config.alarms.overrides.off')}</option>
          </select>
        </label>
        <label className="flex items-center gap-2">
          {t('config.alarms.overrides.priority')}
          <input
            type="number"
            min={1}
            max={1000}
            className={`${fieldClass} w-24`}
            value={value.priority ?? ''}
            placeholder={t('config.alarms.overrides.inherit')}
            onChange={(event) => {
              setValue({ ...value, priority: nullableNumber(event.target.value) });
            }}
          />
        </label>
        <DurationField
          label={t('config.alarms.lifecycle.startDelay')}
          value={value.startDelay}
          optional
          maxSeconds={day}
          onChange={(startDelay) => {
            setValue({ ...value, startDelay });
          }}
        />
        <DurationField
          label={t('config.alarms.lifecycle.endDelay')}
          value={value.endDelay}
          optional
          maxSeconds={day}
          onChange={(endDelay) => {
            setValue({ ...value, endDelay });
          }}
        />
        <label className="flex items-center gap-2">
          {t('config.alarms.procedure')}
          <select
            className={fieldClass}
            value={value.procedure ?? ''}
            onChange={(event) => {
              setValue({ ...value, procedure: event.target.value === '' ? null : event.target.value });
            }}
          >
            <option value="">{t('config.alarms.overrides.inherit')}</option>
            {props.procedures.map((procedure) => (
              <option key={procedure.id} value={procedure.id}>
                {text(procedure.name)}
              </option>
            ))}
          </select>
        </label>
        {error === undefined ? null : <PageError error={error} />}
      </div>
    </Dialog>
  );
}

/** One override of the rule, as the active draft has it. */
function OverrideRow(props: {
  id: string;
  ruleId: string;
  procedures: readonly ProcedureRecord[];
  canEdit: boolean;
  onEdit(document: OverrideDocument, baseVersion: number | undefined): void;
}) {
  const t = useT('app');
  const { culture } = useCulture();
  const text = useNameText();
  const paths = useLocationPaths();
  const tagNames = new Map((useTagRecords().data ?? []).map((tag) => [tag.id, text(tag.name)]));
  const loaded = useDraftObject(alarmTypes.override, props.id);
  const save = useObjectSave(alarmTypes.override, props.id);
  const queryClient = useQueryClient();
  const document = loaded.data?.content as OverrideDocument | undefined;
  if (document === undefined || document.rule !== props.ruleId) {
    return null;
  }
  const scope = document.appliesTo;
  const applies = [
    ...((scope.devices ?? []).length > 0
      ? [t('config.alarms.scope.devicesCount', { count: scope.devices?.length ?? 0 })]
      : []),
    ...(scope.tagsAny ?? []).map((id) => tagNames.get(id) ?? id),
    ...(scope.locationsSubtree ?? []).map((id) => paths.get(id) ?? id),
  ].join(', ');
  const inherit = t('config.alarms.overrides.inherit');
  const enabled = document.enabled;
  return (
    <tr data-testid={`override-${props.id}`}>
      <td>
        <DraftLabel objectRef={{ type: alarmTypes.override, id: props.id }}>{applies}</DraftLabel>
      </td>
      <td>{t(`config.alarms.overrides.levels.${overrideLevel(scope)}`)}</td>
      <td>
        {enabled === undefined || enabled === null
          ? inherit
          : t(enabled ? 'config.alarms.overrides.on' : 'config.alarms.overrides.off')}
      </td>
      <td>{document.priority ?? inherit}</td>
      <td>{document.startDelay == null ? inherit : durationText(document.startDelay, culture)}</td>
      <td>{document.endDelay == null ? inherit : durationText(document.endDelay, culture)}</td>
      <td>
        {document.procedure == null
          ? inherit
          : text(props.procedures.find((procedure) => procedure.id === document.procedure)?.name)}
      </td>
      <td className="flex gap-1">
        <button
          type="button"
          className={buttonClass}
          disabled={!props.canEdit}
          onClick={() => {
            props.onEdit(document, loaded.data?.baseVersion);
          }}
        >
          {t('config.alarms.overrides.edit')}
        </button>
        <button
          type="button"
          className={buttonClass}
          disabled={!props.canEdit}
          onClick={() =>
            void save(undefined, 'delete', loaded.data?.baseVersion).then(() =>
              queryClient.invalidateQueries({ queryKey: alarmKeys.overrides }),
            )
          }
        >
          {t('config.alarms.list.remove')}
        </button>
      </td>
    </tr>
  );
}

/**
 * The rule's overrides (UIF §9 OverridesEditor): per device, tag or location, change enabled, priority, delays or
 * procedure; a table with the "most specific wins" explanation. Each override is its own `alarms.override` entry.
 */
export function OverridesEditor(props: { ruleId: string; procedures: readonly ProcedureRecord[]; canEdit: boolean }) {
  const t = useT('app');
  const { draft } = useDrafts();
  const live = useOverrideRecords().data ?? [];
  const [editing, setEditing] = useState<
    { id: string; isNew: boolean; document: OverrideDocument; baseVersion: number | undefined } | undefined
  >(undefined);
  const ids = [
    ...new Set([
      ...live.filter((candidate) => candidate.rule === props.ruleId).map((candidate) => candidate.id),
      ...(draft?.entries ?? [])
        .filter((entry) => entry.ref.type === alarmTypes.override && entry.operation !== 'delete')
        .map((entry) => entry.ref.id),
    ]),
  ];
  const canEdit = props.canEdit && draft !== undefined;
  return (
    <div className="flex flex-col gap-2 text-sm" data-testid="overrides">
      <p className="text-wp-text-muted" data-testid="overrides-explanation">
        {t('config.alarms.overrides.explanation')}
      </p>
      <table>
        <thead>
          <tr>
            <th scope="col">{t('config.alarms.overrides.appliesTo')}</th>
            <th scope="col">{t('config.alarms.overrides.level')}</th>
            <th scope="col">{t('config.alarms.overrides.enabled')}</th>
            <th scope="col">{t('config.alarms.overrides.priority')}</th>
            <th scope="col">{t('config.alarms.lifecycle.startDelay')}</th>
            <th scope="col">{t('config.alarms.lifecycle.endDelay')}</th>
            <th scope="col">{t('config.alarms.procedure')}</th>
            <th scope="col">
              <span className="sr-only">{t('config.alarms.overrides.actions')}</span>
            </th>
          </tr>
        </thead>
        <tbody>
          {ids.map((id) => (
            <OverrideRow
              key={id}
              id={id}
              ruleId={props.ruleId}
              procedures={props.procedures}
              canEdit={canEdit}
              onEdit={(document, baseVersion) => {
                setEditing({ id, isNew: false, document, baseVersion });
              }}
            />
          ))}
        </tbody>
      </table>
      <button
        type="button"
        className={`${buttonClass} self-start`}
        disabled={!canEdit}
        onClick={() => {
          setEditing({
            id: crypto.randomUUID(),
            isNew: true,
            document: { rule: props.ruleId, appliesTo: {} },
            baseVersion: undefined,
          });
        }}
      >
        {t('config.alarms.overrides.add')}
      </button>
      {props.canEdit && draft === undefined ? (
        <p className="text-wp-text-muted">{t('config.editor.needsDraft')}</p>
      ) : null}
      {editing === undefined ? null : (
        <OverrideDialog
          id={editing.id}
          isNew={editing.isNew}
          initial={editing.document}
          baseVersion={editing.baseVersion}
          procedures={props.procedures}
          onClose={() => {
            setEditing(undefined);
          }}
        />
      )}
    </div>
  );
}
