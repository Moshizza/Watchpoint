import { useT } from '@watchpoint/i18n';
import { TabLink, useTabs } from '@watchpoint/operation';
import { useState } from 'react';
import { useParams } from 'react-router';
import { DraftLabel } from '../drafts/DraftMark.tsx';
import { useDrafts } from '../drafts/DraftProvider.tsx';
import type { EditorParts } from '../forms/ObjectEditor.tsx';
import { ObjectEditor } from '../forms/ObjectEditor.tsx';
import { ConfigPage } from '../shared/ConfigPage.tsx';
import { buttonClass } from '../shared/Dialog.tsx';
import { usePermission } from '../shared/usePermission.ts';
import { CheckField, Field, NameField, fieldClass } from './fields.tsx';
import { customFieldTargets, useCustomFields, useNameText } from './queries.ts';
import { customFieldObjectType, registryTypes, valueTypeOfKind, valueTypes } from './registryTypes.ts';

/** `/config/custom-fields` (UIF §8): the custom fields of devices and locations; open one, create one in the active draft. */
export function CustomFieldsPage() {
  const t = useT('app');
  const text = useNameText();
  const fields = useCustomFields();
  const { draft } = useDrafts();
  const { navigate } = useTabs();
  const canEdit = usePermission('config.registry.edit').allowed;
  const list = fields.data ?? [];
  return (
    <ConfigPage
      path="/config/custom-fields"
      title={t('config.sections.customFields')}
      error={fields.error}
      toolbar={
        canEdit ? (
          <button
            type="button"
            className={buttonClass}
            disabled={draft === undefined}
            onClick={() => {
              navigate(`/config/custom-fields/${crypto.randomUUID()}?new=1`);
            }}
          >
            {t('config.registry.customFields.new')}
          </button>
        ) : null
      }
    >
      <p className="text-sm text-wp-text-muted">{t('config.registry.customFields.intro')}</p>
      {canEdit && draft === undefined ? (
        <p className="text-sm text-wp-text-muted">{t('config.editor.needsDraft')}</p>
      ) : null}
      {fields.data !== undefined && list.length === 0 ? (
        <p className="text-sm">{t('config.registry.customFields.none')}</p>
      ) : null}
      {list.length === 0 ? null : (
        <table className="text-sm" data-testid="custom-fields-table">
          <thead>
            <tr>
              <th scope="col">{t('config.registry.columns.name')}</th>
              <th scope="col">{t('config.registry.customFields.target')}</th>
              <th scope="col">{t('config.registry.customFields.key')}</th>
              <th scope="col">{t('config.registry.customFields.kind')}</th>
              <th scope="col">{t('config.registry.customFields.required')}</th>
            </tr>
          </thead>
          <tbody>
            {list.map((field) => (
              <tr key={field.id} data-testid={`custom-field-row-${field.id}`}>
                <td>
                  <TabLink to={`/config/custom-fields/${field.id}`}>
                    <DraftLabel objectRef={{ type: registryTypes.customField, id: field.id }}>
                      {text(field.label)}
                    </DraftLabel>
                  </TabLink>
                </td>
                <td>{t(`config.registry.types.${field.target}`)}</td>
                <td>{field.key}</td>
                <td>{t(`config.registry.customFields.kinds.${valueTypeOfKind(field.kind)}`)}</td>
                <td>{field.required ? t('config.registry.device.yes') : t('config.registry.device.no')}</td>
              </tr>
            ))}
          </tbody>
        </table>
      )}
    </ConfigPage>
  );
}

const linesOf = (text: string): string[] =>
  text
    .split('\n')
    .map((line) => line.trim())
    .filter((line) => line !== '');

/** The options of a choice, one per line, in the order they are offered. */
function OptionsField(props: { parts: EditorParts }) {
  const t = useT('app');
  const options = (props.parts.value['options'] as string[] | undefined) ?? [];
  const [typed, setTyped] = useState('');
  // The text as typed while it says the same as the document: an empty line does not vanish under the cursor.
  const shown = JSON.stringify(linesOf(typed)) === JSON.stringify(options) ? typed : options.join('\n');
  return (
    <Field label={t('config.registry.customFields.options')} pointer="/options" parts={props.parts}>
      {(id) => (
        <textarea
          id={id}
          className={fieldClass}
          rows={6}
          value={shown}
          disabled={props.parts.readOnly}
          onChange={(event) => {
            setTyped(event.target.value);
            props.parts.setValue({ ...props.parts.value, options: linesOf(event.target.value) });
          }}
        />
      )}
    </Field>
  );
}

/**
 * `/config/custom-fields/:id` (UIF §8): name, what it is for, key, kind, options and required. A new field (`?new=1`) is saved as a `create`
 * entry; how many devices or locations a change or deletion concerns is the server's answer in the draft (CFG §4).
 */
export function CustomFieldEditor() {
  const t = useT('app');
  const id = useParams()['id'] ?? '';
  const { currentPath } = useTabs();
  const isNew = new URLSearchParams(currentPath.split('?')[1] ?? '').get('new') === '1';
  const canEdit = usePermission('config.registry.edit');
  const change = (parts: EditorParts, member: string, value: string) => {
    const next: Record<string, unknown> = {
      ...parts.value,
      target: parts.value['target'] ?? 'device',
      [member]: value,
    };
    if (member === 'valueType' && value !== 'enum') {
      Reflect.deleteProperty(next, 'options');
    }
    parts.setValue(next);
  };
  return (
    <ObjectEditor
      objectType={customFieldObjectType}
      id={id}
      title={t('config.registry.types.customField')}
      isNew={isNew}
      readOnly={canEdit.ready && !canEdit.allowed}
    >
      {(parts) => (
        <div className="flex flex-col gap-3">
          <p className="text-sm text-wp-text-muted">{t('config.registry.customFields.noPersonalData')}</p>
          <NameField parts={parts} label={t('config.registry.columns.name')} />
          <Field label={t('config.registry.customFields.target')} pointer="/target" parts={parts}>
            {(fieldId) => (
              <select
                id={fieldId}
                className={fieldClass}
                value={(parts.value['target'] as string | undefined) ?? 'device'}
                onChange={(event) => {
                  change(parts, 'target', event.target.value);
                }}
              >
                {customFieldTargets.map((target) => (
                  <option key={target} value={target}>
                    {t(`config.registry.types.${target}`)}
                  </option>
                ))}
              </select>
            )}
          </Field>
          <Field label={t('config.registry.customFields.key')} pointer="/key" parts={parts}>
            {(fieldId) => (
              <input
                id={fieldId}
                className={fieldClass}
                value={(parts.value['key'] as string | undefined) ?? ''}
                onChange={(event) => {
                  change(parts, 'key', event.target.value);
                }}
              />
            )}
          </Field>
          <Field label={t('config.registry.customFields.kind')} pointer="/valueType" parts={parts}>
            {(fieldId) => (
              <select
                id={fieldId}
                className={fieldClass}
                value={(parts.value['valueType'] as string | undefined) ?? ''}
                onChange={(event) => {
                  change(parts, 'valueType', event.target.value);
                }}
              >
                <option value="" disabled>
                  {t('config.registry.links.pick')}
                </option>
                {valueTypes.map((kind) => (
                  <option key={kind} value={kind}>
                    {t(`config.registry.customFields.kinds.${kind}`)}
                  </option>
                ))}
              </select>
            )}
          </Field>
          {parts.value['valueType'] === 'enum' ? <OptionsField parts={parts} /> : null}
          <CheckField
            parts={parts}
            name="required"
            label={t('config.registry.customFields.required')}
            fallback={false}
          />
        </div>
      )}
    </ObjectEditor>
  );
}
