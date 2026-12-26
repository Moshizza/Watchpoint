import { ApiError } from '@watchpoint/api-client';
import { formatDateTime, useCulture, useT } from '@watchpoint/i18n';
import { TabLink } from '@watchpoint/operation';
import { ConfirmDialog, SchemaForm, type JSONSchemaProperty } from '@watchpoint/ui';
import { useCallback, useEffect, useMemo, useState, type ReactNode } from 'react';
import { FieldDiff } from '../drafts/DiffView.tsx';
import { useDrafts } from '../drafts/DraftProvider.tsx';
import { useUserTimeZone } from '../drafts/PublishDialog.tsx';
import { stepUpRequired, type DiffChange, type Problem } from '../shared/configApi.ts';
import { PageError } from '../shared/ConfigPage.tsx';
import { buttonClass, primaryButtonClass } from '../shared/Dialog.tsx';
import type { ConfigObjectType, ObjectSchema } from '../shared/objectTypes.ts';
import { fieldIdOf, useCodeText } from '../shared/problems.ts';
import { usePermission } from '../shared/usePermission.ts';
import { useDraftObject, useObjectSave, useSaveInNewDraft } from './useDraftObject.ts';
import { useLeaveGuard } from './useLeaveGuard.tsx';
import { useSoftLock } from './useSoftLock.ts';
import { mergeProblems, validateClient } from './validation.ts';

type Doc = Record<string, unknown>;

/** Messages of one field (UIF §6): problems translated with their arguments. */
export function FieldProblems(props: { messages: readonly string[]; id?: string }) {
  if (props.messages.length === 0) {
    return null;
  }
  return (
    <ul
      data-testid="field-problems"
      {...(props.id === undefined ? {} : { id: props.id })}
      className="text-xs text-wp-state-alarm-fg"
    >
      {props.messages.map((message, index) => (
        <li key={index}>{message}</li>
      ))}
    </ul>
  );
}

const isSecret = (property: JSONSchemaProperty | undefined) => property?.['x-wp-ui']?.secret === true;

/** True for a stored secret marker (`$secretRef`, or `{ "$set": true }`): shown as "•••• (set)", never as a value. */
export const isSecretMarker = (value: unknown): boolean =>
  typeof value === 'object' && value !== null && ('$secretRef' in value || '$set' in value);

/**
 * The document sent for `value` (UIF §6): empty values dropped, a typed secret sent as `{ "$secret": value }`, an
 * untouched secret marker kept as it was.
 */
export function documentToSend(schema: ObjectSchema | undefined, value: Doc): Doc {
  const result: Doc = {};
  for (const [key, field] of Object.entries(value)) {
    if (field === '' || field === undefined) {
      continue;
    }
    result[key] = isSecret(schema?.properties[key]) && typeof field === 'string' ? { $secret: field } : field;
  }
  return result;
}

/** What custom (typed) parts of an editor receive (pickers, CEL editor…). */
export interface EditorParts {
  value: Doc;
  setValue(next: Doc): void;
  /** Messages of the field at a JSON pointer. */
  messagesAt(pointer: string): string[];
  /** Every message by JSON pointer, for parts that draw a form of their own (connector settings). */
  errors: Readonly<Record<string, string>>;
  /** Messages of the fields at or under a JSON pointer (e.g. every problem of `/trigger`). */
  messagesUnder(pointer: string): string[];
  readOnly: boolean;
}

const same = (a: unknown, b: unknown) => JSON.stringify(a) === JSON.stringify(b);

/** The fields that differ between two documents, with both values. */
const changesBetween = (before: Doc, after: Doc): DiffChange[] =>
  [...new Set([...Object.keys(before), ...Object.keys(after)])]
    .filter((key) => !same(before[key], after[key]))
    .map((key) => ({ path: `/${key}`, before: before[key], after: after[key] }));

/**
 * The editor page of one object (UIF §6): title, toolbar (save, revert, delete, history), one section per schema group
 * (`x-wp-ui.groups`) rendered by `SchemaForm`, custom parts for the typed fields; client validation merged with
 * the server's problems by JSON pointer; unsaved-changes guard; soft lock for lockable types (UIF §5.8).
 */
export function ObjectEditor(props: {
  objectType: ConfigObjectType;
  id: string;
  title: string;
  /** A new object: no lock, saved as a `create` entry. */
  isNew?: boolean;
  /** The caller may view but not edit this object (scope-dependent permission, UIF-U-069). */
  readOnly?: boolean;
  /** Extra toolbar actions (e.g. the orphaned device's keep/delete, UIF-U-056). */
  actions?: ReactNode;
  /** Stands above the form, also when the object is deleted in the draft and has none. */
  notice?: ReactNode;
  /** A custom part holds input it cannot turn into the document yet (e.g. a typed value that does not parse). */
  invalid?: boolean;
  /** The form goes back to the saved document: custom parts drop the input they hold. */
  onRevert?(): void;
  children?: (parts: EditorParts) => ReactNode;
}) {
  const t = useT('app');
  const codeText = useCodeText();
  const { culture } = useCulture();
  const timeZone = useUserTimeZone();
  const { objectType, id } = props;
  const ref = useMemo(() => ({ type: objectType.type, id }), [objectType.type, id]);
  const { api, draft, draftId, focus, update } = useDrafts();
  const loaded = useDraftObject(objectType.type, id, { enabled: props.isNew !== true });
  const save = useObjectSave(objectType.type, id);
  const saveInNewDraft = useSaveInNewDraft(objectType.type, id);
  const { refetch } = loaded;
  const readAgain = useCallback(async () => {
    await refetch();
  }, [refetch]);
  const lock = useSoftLock(ref, objectType.lockable === true && props.isNew !== true, readAgain);
  const breakLocks = usePermission('config.locks.break');
  const [baseline, setBaseline] = useState<Doc>({});
  const [value, setValue] = useState<Doc>({});
  const [serverProblems, setServerProblems] = useState<Problem[] | undefined>(undefined);
  const [status, setStatus] = useState<'saved' | 'draft' | 'conflict' | 'confirm' | undefined>(undefined);
  // What someone else changed since this document was loaded, while that is in the way of a save.
  const [theirs, setTheirs] = useState<readonly DiffChange[]>([]);
  const [error, setError] = useState<unknown>(undefined);
  const [takingOver, setTakingOver] = useState(false);
  const [reason, setReason] = useState('');
  const [saving, setSaving] = useState(false);
  const dirty = !same(value, baseline);
  const leaveQuestion = useLeaveGuard(dirty);

  // A newly loaded document replaces the form unless the user has unsaved changes to the same object. While rendering, not
  // in an effect: an effect runs some time after the form is open, and would replace what was typed until then.
  // With unsaved changes, another document than the one the form started from is a conflict: a save would send the new
  // version with the old document, and undo what the other person changed. Not during a save, which brings its own.
  const data = loaded.data;
  const [shown, setShown] = useState<{ id: string; draftId: string | undefined; data: typeof data } | undefined>(
    undefined,
  );
  const sameObject = shown?.id === id;
  const inForm = sameObject && shown.draftId === draftId;
  if (data !== undefined && !saving && (!inForm || shown.data !== data)) {
    if (!dirty || !sameObject) {
      setBaseline(data.content ?? {});
      setValue(data.content ?? {});
    } else if (!same(data.content ?? {}, baseline)) {
      setStatus('conflict');
      setTheirs(data.content == null ? [] : changesBetween(baseline, data.content));
    }
    setShown({ id, draftId, data });
  }

  const schema = objectType.schema;
  const draftProblems = useMemo(
    () => draft?.problems.filter((problem) => problem.object?.type === ref.type && problem.object.id === ref.id) ?? [],
    [draft, ref],
  );
  const problems = serverProblems ?? draftProblems;
  const clientProblems = useMemo(() => {
    const checked: Doc = {};
    for (const [key, field] of Object.entries(value)) {
      if (field !== '' && !isSecretMarker(field)) {
        checked[key] = field;
      }
    }
    return validateClient(schema, checked);
  }, [schema, value]);
  const fieldErrors = mergeProblems(
    clientProblems,
    problems,
    (problem) => t(problem.key, problem.args),
    (problem) => codeText(problem.code, problem.args),
  );
  const unplaced = problems.filter(
    (problem) =>
      problem.path === null ||
      problem.path === undefined ||
      problem.path === '' ||
      schema?.properties[problem.path.split('/')[1] ?? ''] === undefined,
  );

  // Validation panel → this editor: focus the field of the problem.
  const focusNonce = focus?.nonce;
  useEffect(() => {
    if (focus === undefined || focus.ref.type !== ref.type || focus.ref.id !== ref.id || data === undefined) {
      return;
    }
    const fieldId = fieldIdOf(focus.path);
    if (fieldId !== undefined) {
      document.getElementById(fieldId)?.focus();
    }
    // Only a new request moves the focus.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [focusNonce, data]);

  // Read-only while someone else holds the lock, or outside the caller's scope (UIF-U-069: the server stays the authority).
  // Also until the document is in the form: what is typed before would be saved as the whole object.
  const loading = props.isNew !== true && (data === undefined || !inForm);
  const readOnly = loading || lock.state.kind === 'other' || props.readOnly === true;
  const canSave = draft !== undefined || objectType.quickEdit !== undefined;

  const store = async (operation: 'create' | 'update' | 'delete') => {
    setSaving(true);
    try {
      setError(undefined);
      const sent = documentToSend(schema, value);
      const outcome = await save(operation === 'delete' ? undefined : sent, operation, loaded.data?.baseVersion);
      if (outcome.kind === 'conflict') {
        setStatus('conflict');
        const fresh = (await loaded.refetch()).data?.content;
        setTheirs(fresh == null ? [] : changesBetween(baseline, fresh));
        return;
      }
      setBaseline(value);
      if (outcome.kind === 'draft') {
        setServerProblems(outcome.problems);
        setStatus('draft');
      } else {
        setServerProblems(undefined);
        setStatus(outcome.kind === 'saved' ? 'saved' : undefined);
      }
    } catch (failure) {
      // A quick edit cannot carry the confirmation this change needs: a draft can, when it is published.
      if (stepUpRequired(failure)) {
        setStatus('confirm');
      } else {
        setError(failure);
        if (failure instanceof ApiError && failure.fieldErrors.length > 0) {
          setServerProblems(
            failure.fieldErrors.map((field) => ({ severity: 'error', object: null, fixes: [], ...field })),
          );
        }
      }
    } finally {
      setSaving(false);
    }
  };

  const storeInNewDraft = async () => {
    setSaving(true);
    try {
      setError(undefined);
      const sent = documentToSend(schema, value);
      setServerProblems(await saveInNewDraft(props.title, sent, operation, loaded.data?.baseVersion));
      setBaseline(value);
      setStatus('draft');
    } catch (failure) {
      setError(failure);
    } finally {
      setSaving(false);
    }
  };

  // Deleted in the active draft: there is no document to show, only what stands in the way and the way back.
  const deletion = draft?.entries.find(
    (entry) => entry.ref.type === ref.type && entry.ref.id === ref.id && entry.operation === 'delete',
  );
  const keep = async (entryId: string) => {
    if (draft === undefined) {
      return;
    }
    setSaving(true);
    try {
      setError(undefined);
      update(await api.removeEntry(draft, entryId));
      setServerProblems(undefined);
      setStatus(undefined);
      await loaded.refetch();
    } catch (failure) {
      setError(failure);
    } finally {
      setSaving(false);
    }
  };

  // Reload after a conflict: take live, then put the fields this user changed back on top (merge).
  const reload = async (merge: boolean) => {
    const changed = Object.keys(value).filter((key) => !same(value[key], baseline[key]));
    const fresh = (await loaded.refetch()).data?.content ?? {};
    const merged = merge ? { ...fresh, ...Object.fromEntries(changed.map((key) => [key, value[key]])) } : fresh;
    setBaseline(fresh);
    setValue(merged);
    if (!merge) {
      props.onRevert?.();
    }
    setStatus(undefined);
    setTheirs([]);
  };

  const groups = schema?.['x-wp-ui']?.groups ?? [];
  // Fields marked `x-wp-ui.custom` are validated with the schema but drawn by the editor's own parts.
  const drawn = (key: string) => schema?.properties[key]?.['x-wp-ui']?.custom !== true;
  const sectionOf = (key: string) => {
    const group = schema?.properties[key]?.['x-wp-ui']?.group;
    return group !== undefined && groups.some((candidate) => candidate.id === group) ? group : '';
  };
  const sections = [{ id: '', title: '' }, ...groups].filter((group) =>
    Object.keys(schema?.properties ?? {}).some((key) => drawn(key) && sectionOf(key) === group.id),
  );
  const subSchema = (group: string): ObjectSchema => ({
    type: 'object',
    properties: Object.fromEntries(
      Object.entries(schema?.properties ?? {}).filter(([key]) => drawn(key) && sectionOf(key) === group),
    ),
    ...(schema?.required === undefined ? {} : { required: schema.required }),
  });
  const parts: EditorParts = {
    value,
    setValue,
    messagesAt: (pointer) => (fieldErrors[pointer] === undefined ? [] : [fieldErrors[pointer]]),
    errors: fieldErrors,
    messagesUnder: (pointer) =>
      Object.entries(fieldErrors)
        .filter(([path]) => path === pointer || path.startsWith(`${pointer}/`))
        .map(([, message]) => message),
    readOnly,
  };
  const operation = props.isNew === true || loaded.data?.source === 'missing' ? 'create' : 'update';

  return (
    <section aria-label={props.title} data-testid="object-editor" className="flex flex-col gap-3">
      <header className="flex flex-wrap items-center gap-2">
        <h1 className="text-lg font-semibold">{props.title}</h1>
        {dirty ? <span className="text-xs text-wp-text-muted">{t('config.editor.unsavedMark')}</span> : null}
        <div role="toolbar" aria-label={t('config.editor.toolbar')} className="flex flex-1 justify-end gap-2">
          {deletion === undefined ? (
            <>
              <button
                type="button"
                className={primaryButtonClass}
                disabled={!dirty || readOnly || !canSave || saving || status === 'conflict' || props.invalid === true}
                onClick={() => void store(operation)}
              >
                {t('form.save')}
              </button>
              <button
                type="button"
                className={buttonClass}
                disabled={!dirty && props.invalid !== true}
                onClick={() => {
                  if (status === 'conflict') {
                    void reload(false);
                    return;
                  }
                  setValue(baseline);
                  props.onRevert?.();
                }}
              >
                {t('config.editor.revert')}
              </button>
              {props.actions}
              {draft !== undefined && operation === 'update' && objectType.permanent !== true ? (
                <button type="button" className={buttonClass} disabled={readOnly} onClick={() => void store('delete')}>
                  {t('config.editor.delete')}
                </button>
              ) : null}
            </>
          ) : (
            <button
              type="button"
              className={buttonClass}
              disabled={props.readOnly === true || saving}
              onClick={() => void keep(deletion.entryId)}
            >
              {t('config.editor.keep')}
            </button>
          )}
          <TabLink
            to={`/config/versions?type=${encodeURIComponent(ref.type)}&objectId=${encodeURIComponent(ref.id)}`}
            className={buttonClass}
          >
            {t('config.editor.history')}
          </TabLink>
        </div>
      </header>
      {lock.state.kind === 'other' ? (
        <div role="status" data-testid="lock-banner" className="flex items-center gap-2 text-sm">
          <span>
            {t('config.locks.heldBy', {
              user: lock.state.lock.userName ?? lock.state.lock.user,
              since: formatDateTime(lock.state.lock.acquiredAt, { culture, timeZone, style: 'short' }),
            })}
          </span>
          {breakLocks.allowed ? (
            <button
              type="button"
              className={buttonClass}
              onClick={() => {
                setTakingOver(true);
              }}
            >
              {t('config.locks.takeOver')}
            </button>
          ) : null}
        </div>
      ) : null}
      {status === 'conflict' ? (
        <div role="alert" data-testid="conflict-prompt" className="flex flex-wrap items-center gap-2 text-sm">
          <span>{t('config.editor.conflict')}</span>
          <button type="button" className={buttonClass} onClick={() => void reload(true)}>
            {t('config.editor.merge')}
          </button>
          <button type="button" className={buttonClass} onClick={() => void reload(false)}>
            {t('config.editor.reload')}
          </button>
          {theirs.length === 0 ? null : <FieldDiff changes={theirs} type={objectType.type} />}
        </div>
      ) : null}
      {status === 'confirm' && draft === undefined && dirty ? (
        <div role="alert" data-testid="confirm-prompt" className="flex flex-wrap items-center gap-2 text-sm">
          <span>{t('config.editor.confirmNeeded')}</span>
          <button type="button" className={buttonClass} disabled={saving} onClick={() => void storeInNewDraft()}>
            {t('config.editor.saveInNewDraft')}
          </button>
        </div>
      ) : null}
      {deletion !== undefined ? (
        <p role="status" className="text-sm">
          {t('config.editor.deletedInDraft')}
        </p>
      ) : status === 'saved' ? (
        <p role="status" className="text-sm">
          {t('config.editor.saved')}
        </p>
      ) : status === 'draft' ? (
        <p role="status" className="text-sm">
          {t('config.editor.savedInDraft')}
        </p>
      ) : null}
      {!canSave ? <p className="text-sm text-wp-text-muted">{t('config.editor.needsDraft')}</p> : null}
      {error === undefined ? null : <PageError error={error} />}
      {loaded.error === null ? null : <PageError error={loaded.error} />}
      <FieldProblems messages={unplaced.map((problem) => codeText(problem.code, problem.args))} />
      {props.notice == null ? null : <fieldset disabled={readOnly}>{props.notice}</fieldset>}
      {deletion !== undefined ? null : (
        <fieldset disabled={readOnly} className="flex flex-col gap-3">
          {sections.map((group) => (
            <section
              key={group.id}
              data-testid={`editor-group-${group.id === '' ? 'main' : group.id}`}
              aria-label={group.title === '' ? props.title : group.title}
            >
              {group.title === '' ? null : <h2 className="mb-1 font-medium">{group.title}</h2>}
              <SchemaForm
                schema={subSchema(group.id)}
                values={value}
                onChange={(next) => {
                  setValue({ ...value, ...next });
                }}
                fieldErrors={fieldErrors}
              />
            </section>
          ))}
          {props.children?.(parts)}
        </fieldset>
      )}
      {leaveQuestion}
      <ConfirmDialog
        open={takingOver}
        onOpenChange={setTakingOver}
        onConfirm={() =>
          void lock.takeOver(reason.trim()).catch((failure: unknown) => {
            setError(failure);
          })
        }
        title={t('config.locks.takeOverTitle')}
        description={t('config.locks.takeOverText')}
        confirmLabel={t('config.locks.takeOver')}
        confirmDisabled={reason.trim() === ''}
      >
        <label className="flex flex-col gap-1 text-sm">
          {t('config.locks.reason')}
          <textarea
            value={reason}
            onChange={(event) => {
              setReason(event.target.value);
            }}
            className="rounded border border-wp-border bg-wp-surface px-2 py-1"
          />
        </label>
      </ConfirmDialog>
    </section>
  );
}
