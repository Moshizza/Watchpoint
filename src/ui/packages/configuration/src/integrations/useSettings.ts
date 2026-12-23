import { useMemo, useState } from 'react';
import type { ClientProblem } from '../forms/validation.ts';
import type { ConnectorSettings } from './integrationsApi.ts';
import {
  initialValues,
  plainSchema,
  settingsDocument,
  settingsFields,
  settingsProblems,
  type SettingsField,
  type SettingsSchema,
  type SettingsValues,
} from './settings.ts';

/** The state of a settings form: values by field, the document they make and its client-side problems. */
export interface SettingsState {
  fields: readonly SettingsField[];
  values: SettingsValues;
  setValues(values: SettingsValues): void;
  document: Record<string, unknown>;
  /** The document other values would make. */
  documentOf(values: SettingsValues): Record<string, unknown>;
  problems: readonly ClientProblem[];
  /** Fields whose text is not a value yet (JSON being typed). */
  invalid: readonly string[];
  setInvalid(invalid: readonly string[]): void;
}

const empty: SettingsSchema = { type: 'object', properties: {} };

/**
 * Keeps a settings form over `stored`. The form starts again when the schema or `resetKey` changes (another connector, a
 * reload, a revert), not on every keystroke.
 */
export function useSettings(
  schema: ConnectorSettings['settings'] | null | undefined,
  stored: Record<string, unknown>,
  resetKey: string,
): SettingsState {
  const current = schema ?? empty;
  const fields = useMemo(() => settingsFields(current), [current]);
  const plain = useMemo(() => plainSchema(current), [current]);
  const [form, setForm] = useState(() => ({
    fields,
    resetKey,
    stored,
    values: initialValues(fields, stored),
    invalid: [] as readonly string[],
  }));
  let active = form;
  if (form.fields !== fields || form.resetKey !== resetKey) {
    active = { fields, resetKey, stored, values: initialValues(fields, stored), invalid: [] };
    setForm(active);
  }
  const document = useMemo(
    () => settingsDocument(active.fields, active.values, active.stored),
    [active.fields, active.values, active.stored],
  );
  const problems = useMemo(() => settingsProblems(current, plain, document), [current, plain, document]);
  return {
    fields,
    values: active.values,
    setValues: (values) => {
      setForm((previous) => ({ ...previous, values }));
    },
    document,
    documentOf: (values) => settingsDocument(active.fields, values, active.stored),
    problems,
    invalid: active.invalid,
    setInvalid: (invalid) => {
      setForm((previous) => ({ ...previous, invalid }));
    },
  };
}
