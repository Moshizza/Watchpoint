import { useQueryClient } from '@tanstack/react-query';
import { ApiError, type FieldError } from '@watchpoint/api-client';
import { useT } from '@watchpoint/i18n';
import { useState } from 'react';
import { FieldProblems, ObjectEditor, type EditorParts } from '../forms/ObjectEditor.tsx';
import { CheckField, Field, fieldClass, LocationField, NameField, setMember } from '../registry/fields.tsx';
import { PageError } from '../shared/ConfigPage.tsx';
import { primaryButtonClass } from '../shared/Dialog.tsx';
import { usePermission } from '../shared/usePermission.ts';
import { ConnectionTest } from './ConnectionTest.tsx';
import { connectionObjectType } from './connectionType.ts';
import type { ConnectionRecord, ConnectorSettings, PackageRecord } from './integrationsApi.ts';
import { integrationKeys, useIntegrationsApi, usePackages, useSettingsSchema } from './queries.ts';
import { secretsToSend } from './settings.ts';
import { DurationField, SecretsForm, SettingsForm } from './SettingsForm.tsx';
import { useIntegrationTexts } from './texts.ts';
import { useSettings } from './useSettings.ts';

/** The connector's settings inside the connection's document (`/settings/…`). */
function SettingsPart(props: {
  parts: EditorParts;
  connection: ConnectionRecord;
  schema: ConnectorSettings;
  typed: Readonly<Record<string, string>>;
  onInvalid(invalid: boolean): void;
}) {
  const t = useT('app');
  const { parts, connection, schema } = props;
  const stored = (parts.value['settings'] ?? {}) as Record<string, unknown>;
  const text = JSON.stringify(stored);
  // The form starts again when the document changes from outside (loaded, reverted), not when it changes it itself.
  const [form, setForm] = useState({ text, count: 0 });
  let { count } = form;
  if (text !== form.text) {
    count += 1;
    setForm({ text, count });
  }
  return (
    <SettingsFields
      key={count}
      parts={parts}
      connection={connection}
      schema={schema}
      stored={stored}
      typed={props.typed}
      onDocument={(document) => {
        setForm({ text: JSON.stringify(document), count });
        setMember(parts, 'settings', document);
      }}
      onInvalid={props.onInvalid}
      title={t('config.integrations.settings.title')}
    />
  );
}

function SettingsFields(props: {
  parts: EditorParts;
  connection: ConnectionRecord;
  schema: ConnectorSettings;
  stored: Record<string, unknown>;
  typed: Readonly<Record<string, string>>;
  title: string;
  onDocument(document: Record<string, unknown>): void;
  onInvalid(invalid: boolean): void;
}) {
  const t = useT('app');
  const { parts, connection, schema } = props;
  const settings = useSettings(schema.settings, props.stored, connection.id);
  const errors: Record<string, string> = {};
  for (const problem of settings.problems) {
    errors[problem.path] ??= t(problem.key, problem.args);
  }
  for (const [pointer, message] of Object.entries(parts.errors)) {
    if (pointer.startsWith('/settings/')) {
      errors[pointer.slice('/settings'.length)] = message;
    }
  }
  return (
    <section aria-label={props.title} className="flex flex-col gap-3">
      <h2 className="font-medium">{props.title}</h2>
      <SettingsForm
        connector={connection}
        schema={schema}
        fields={settings.fields}
        values={settings.values}
        errors={errors}
        onInvalid={(invalid) => {
          settings.setInvalid(invalid);
          props.onInvalid(invalid.length > 0);
        }}
        onChange={(values) => {
          settings.setValues(values);
          props.onDocument(settings.documentOf(values));
        }}
      />
      <ConnectionTest
        hasSecrets={schema.secrets.length > 0}
        request={
          settings.invalid.length > 0
            ? undefined
            : {
                packageId: connection.packageId,
                packageVersion: connection.packageVersion,
                serverType: connection.serverType,
                settings: settings.document,
                secrets: secretsToSend(props.typed),
                connectionId: connection.id,
              }
        }
      />
    </section>
  );
}

function HostModeField(props: { parts: EditorParts; package: PackageRecord | undefined; stored: string }) {
  const t = useT('app');
  // The document does not name a host: a remote connection stays remote, others cannot become it here.
  const modes =
    props.stored === 'remote'
      ? ['remote']
      : ['inProcess', 'isolated'].filter(
          (mode) => mode !== 'inProcess' || mode === props.stored || props.package?.isolation === 'inProcessAllowed',
        );
  return (
    <Field label={t('config.integrations.placement.hostMode')} pointer="/hostMode" parts={props.parts}>
      {(id) => (
        <select
          id={id}
          className={fieldClass}
          value={(props.parts.value['hostMode'] as string | undefined) ?? props.stored}
          onChange={(event) => {
            setMember(props.parts, 'hostMode', event.target.value);
          }}
        >
          {modes.map((mode) => (
            <option key={mode} value={mode}>
              {t(`config.integrations.hostModes.${mode}`)}
            </option>
          ))}
        </select>
      )}
    </Field>
  );
}

/**
 * The secrets of a connection, saved on their own (UIF §7.3): they are never part of a draft, so they apply at once;
 * the form says so before they are saved.
 */
function SecretsPart(props: {
  connection: ConnectionRecord;
  schema: ConnectorSettings;
  typed: Record<string, string>;
  onTyped(typed: Record<string, string>): void;
}) {
  const t = useT('app');
  const texts = useIntegrationTexts();
  const integrations = useIntegrationsApi();
  const queryClient = useQueryClient();
  const { connection, schema, typed } = props;
  const [busy, setBusy] = useState(false);
  const [saved, setSaved] = useState(false);
  const [error, setError] = useState<unknown>(undefined);
  const [fields, setFields] = useState<readonly FieldError[]>([]);
  const sent = secretsToSend(typed);
  if (schema.secrets.length === 0) {
    return null;
  }
  const save = async () => {
    setBusy(true);
    setError(undefined);
    setFields([]);
    try {
      await integrations.patchConnection(connection.id, { secrets: sent }, connection.version);
      props.onTyped({});
      setSaved(true);
    } catch (failure) {
      if (failure instanceof ApiError && failure.fieldErrors.length > 0) {
        setFields(failure.fieldErrors);
      } else {
        setError(failure);
      }
    }
    // The connection has a new version: the editor of the other fields must know it.
    await Promise.all([
      queryClient.invalidateQueries({ queryKey: integrationKeys.connections }),
      queryClient.invalidateQueries({ queryKey: ['config', 'object'] }),
    ]);
    setBusy(false);
  };
  return (
    <div className="flex flex-col gap-2">
      <SecretsForm
        connector={connection}
        fields={schema.secrets}
        stored={connection.secrets}
        typed={typed}
        errors={Object.fromEntries(
          fields.map((field) => [field.path, texts.problem(connection.packageId, field.code, field.args)]),
        )}
        onChange={(next) => {
          setSaved(false);
          props.onTyped(next);
        }}
      />
      <p className="text-sm" data-testid="secrets-note">
        {t('config.integrations.settings.secretsNote')}
      </p>
      <div className="flex items-center gap-2">
        <button
          type="button"
          className={primaryButtonClass}
          disabled={busy || Object.keys(sent).length === 0}
          onClick={() => void save()}
        >
          {t('config.integrations.settings.saveSecrets')}
        </button>
        {saved ? (
          <span role="status" className="text-sm">
            {t('config.integrations.settings.secretsSaved')}
          </span>
        ) : null}
      </div>
      <FieldProblems
        messages={fields
          .filter((field) => !field.path.startsWith('/secrets/'))
          .map((field) => texts.problem(connection.packageId, field.code, field.args))}
      />
      {error === undefined ? null : <PageError error={error} />}
    </div>
  );
}

/** Name, placement and settings of a connection (quick edit or draft, UIF §7.3), and its secrets. */
export function ConnectionEditor(props: { connection: ConnectionRecord }) {
  const t = useT('app');
  const { connection } = props;
  const edit = usePermission('config.integrations.edit');
  const schema = useSettingsSchema({
    packageId: connection.packageId,
    version: connection.packageVersion,
    serverType: connection.serverType,
  });
  const record = usePackages().data?.find(
    (candidate) => candidate.id === connection.packageId && candidate.version === connection.packageVersion,
  );
  const [typed, setTyped] = useState<Record<string, string>>({});
  const [invalid, setInvalid] = useState(false);
  const readOnly = edit.ready && !edit.allowed;
  return (
    <div className="flex flex-col gap-4">
      <ObjectEditor
        objectType={connectionObjectType}
        id={connection.id}
        title={t('config.integrations.details.configuration')}
        readOnly={readOnly}
        invalid={invalid}
      >
        {(parts) => (
          <>
            <NameField parts={parts} label={t('config.integrations.placement.name')} />
            <LocationField parts={parts} pointer="/locationId" label={t('config.integrations.placement.location')} />
            <CheckField
              parts={parts}
              name="autoImport"
              label={t('config.integrations.placement.autoImport')}
              fallback={false}
            />
            <Field
              label={t('config.integrations.placement.describeInterval')}
              pointer="/describeInterval"
              parts={parts}
            >
              {(id) => (
                <DurationField
                  key={parts.value['describeInterval'] === undefined ? 'loading' : 'loaded'}
                  id={id}
                  value={parts.value['describeInterval'] as string | undefined}
                  onChange={(value) => {
                    setMember(parts, 'describeInterval', value);
                  }}
                />
              )}
            </Field>
            <HostModeField parts={parts} package={record} stored={connection.hostMode} />
            {schema.data === undefined || parts.value['serverType'] === undefined ? null : (
              <SettingsPart
                parts={parts}
                connection={connection}
                schema={schema.data}
                typed={typed}
                onInvalid={setInvalid}
              />
            )}
          </>
        )}
      </ObjectEditor>
      {schema.error === null ? null : <PageError error={schema.error} />}
      {schema.data === undefined || readOnly ? null : (
        <SecretsPart connection={connection} schema={schema.data} typed={typed} onTyped={setTyped} />
      )}
    </div>
  );
}
