import { useQueryClient } from '@tanstack/react-query';
import { ApiError } from '@watchpoint/api-client';
import { useT } from '@watchpoint/i18n';
import { useErrorText, useOperation, useTabs } from '@watchpoint/operation';
import { ConfirmDialog } from '@watchpoint/ui';
import { useEffect, useId, useRef, useState } from 'react';
import { useParams } from 'react-router';
import { FieldDiff } from '../drafts/DiffView.tsx';
import { useLeaveGuard } from '../forms/useLeaveGuard.tsx';
import { FieldProblems } from '../forms/ObjectEditor.tsx';
import { fieldClass } from '../registry/fields.tsx';
import { ConfigPage, PageError } from '../shared/ConfigPage.tsx';
import { buttonClass, primaryButtonClass } from '../shared/Dialog.tsx';
import { withValueAt } from '../shared/problems.ts';
import { configPermissions } from '../shared/routes.ts';
import { usePermission } from '../shared/usePermission.ts';
import { TextField, TickField, type ChannelForm } from './channelFields.tsx';
import { KindForm, QuotaForm } from './ChannelForms.tsx';
import {
  channelChanges,
  channelKinds,
  channelsApi,
  channelsKey,
  newChannel,
  notificationsRoot,
  shownChanges,
  useChannels,
  withMyChanges,
  withoutEmpty,
  type ChannelDocument,
  type ChannelKind,
  type ChannelRecord,
} from './channels.ts';

const same = (a: unknown, b: unknown) => JSON.stringify(withoutEmpty(a)) === JSON.stringify(withoutEmpty(b));

/** What is wrong with the fields of a channel, by JSON pointer into its document. */
function useFieldMessages(error: unknown): { at: string; message: string }[] {
  const t = useT('app');
  const errorText = useErrorText();
  if (!(error instanceof ApiError)) {
    return [];
  }
  const texts = errorText(error).fields;
  return error.fieldErrors.map((field, index) => {
    const reason = field.args['reason'];
    const text = typeof reason === 'string' ? t(`config.notifications.reasons.${reason}`) : '⟦';
    return {
      at: field.path.replace(/^\/document/, ''),
      message: text.startsWith('⟦') ? (texts[index]?.message ?? field.code) : text,
    };
  });
}

/** Problems of a whole part of the document: no field shows them. */
const wholeParts = new Set(['', '/kind', '/email', '/email/oAuth', '/sms', '/sms/modem', '/webhook', '/secrets']);

/** Sends a test message through the channel as it is stored (NOT §12). */
function TestForm(props: { channel: ChannelRecord; dirty: boolean }) {
  const t = useT('app');
  const { api } = useOperation();
  const id = useId();
  const { kind, instanceId } = props.channel.document;
  const [address, setAddress] = useState('');
  const [busy, setBusy] = useState(false);
  const [outcome, setOutcome] = useState<{ success: boolean; detail?: string | null } | undefined>(undefined);
  const [error, setError] = useState<unknown>(undefined);
  const send = async () => {
    setBusy(true);
    setOutcome(undefined);
    setError(undefined);
    try {
      setOutcome(await channelsApi(api).test(instanceId, address.trim()));
    } catch (failure) {
      setError(failure);
    } finally {
      setBusy(false);
    }
  };
  return (
    <section aria-label={t('config.notifications.test')} className="flex flex-col gap-2 text-sm">
      <h2 className="font-medium">{t('config.notifications.test')}</h2>
      <div className="flex flex-wrap items-end gap-2">
        {kind === 'webhook' ? null : (
          <div className="flex flex-col gap-1">
            <label htmlFor={id}>{t(`config.notifications.testTo.${kind}`)}</label>
            <input
              id={id}
              dir="ltr"
              type={kind === 'email' ? 'email' : 'tel'}
              className={fieldClass}
              value={address}
              onChange={(event) => {
                setAddress(event.target.value);
              }}
            />
          </div>
        )}
        <button
          type="button"
          className={buttonClass}
          disabled={busy || props.dirty || (kind !== 'webhook' && address.trim() === '')}
          onClick={() => void send()}
        >
          {t('config.notifications.sendTest')}
        </button>
      </div>
      {props.dirty ? <p className="text-wp-text-muted">{t('config.notifications.testSaveFirst')}</p> : null}
      {outcome === undefined ? null : (
        <p role="status" data-testid="test-outcome" data-success={outcome.success}>
          {outcome.success
            ? t('config.notifications.testSent')
            : t('config.notifications.testFailed', { detail: outcome.detail ?? '' })}
        </p>
      )}
      {error === undefined ? null : <PageError error={error} />}
    </section>
  );
}

function Editor(props: { channel: ChannelRecord | undefined; canEdit: boolean }) {
  const t = useT('app');
  const { api } = useOperation();
  const { navigate } = useTabs();
  const queryClient = useQueryClient();
  const [stored, setStored] = useState(props.channel);
  const [document, setDocument] = useState<ChannelDocument>(props.channel?.document ?? newChannel('email'));
  const [secrets, setSecrets] = useState<Record<string, string>>({});
  const [error, setError] = useState<unknown>(undefined);
  // What somebody else stored meanwhile, while that is in the way of a save.
  const [theirs, setTheirs] = useState<ChannelRecord | undefined>(undefined);
  const [saving, setSaving] = useState(false);
  const [saved, setSaved] = useState(false);
  const [deleting, setDeleting] = useState(false);
  const messages = useFieldMessages(error);
  const dirty = Object.keys(secrets).length > 0 || !same(document, stored?.document ?? newChannel(document.kind));
  const leaveQuestion = useLeaveGuard(dirty && !saving);

  // After a refused save the first wrong field is where to go on.
  const fields = useRef<HTMLFieldSetElement>(null);
  useEffect(() => {
    if (error !== undefined && !saving) {
      fields.current?.querySelector<HTMLElement>('[aria-invalid="true"]')?.focus();
    }
  }, [error, saving]);

  // Somebody else changed the channel: the page follows as long as nothing is typed.
  if (props.channel !== undefined && props.channel.version !== stored?.version && !dirty) {
    setStored(props.channel);
    setDocument(props.channel.document);
  }

  const show = (channel: ChannelRecord) => {
    setStored(channel);
    setDocument(channel.document);
    setSecrets({});
    setError(undefined);
    setTheirs(undefined);
  };
  const form: ChannelForm = {
    document,
    set: (pointer, value) => {
      setSaved(false);
      setDocument((current) => withValueAt(current, pointer, value) as ChannelDocument);
    },
    secrets,
    setSecret: (pointer, value) => {
      setSaved(false);
      setSecrets((current) => {
        const rest = Object.fromEntries(Object.entries(current).filter(([at]) => at !== pointer));
        return value === undefined ? rest : { ...rest, [pointer]: value };
      });
    },
    messagesAt: (pointer) => messages.filter((m) => m.at === pointer).map((m) => m.message),
    problemUnder: (pointer) => messages.some((m) => m.at === pointer || m.at.startsWith(`${pointer}/`)),
  };
  const run = async (action: () => Promise<void>) => {
    setSaving(true);
    setError(undefined);
    setTheirs(undefined);
    try {
      await action();
    } catch (failure) {
      if (failure instanceof ApiError && (failure.status === 409 || failure.status === 412)) {
        const all = await channelsApi(api)
          .list()
          .catch(() => undefined);
        if (all !== undefined) {
          queryClient.setQueryData<ChannelRecord[]>(channelsKey, all);
        }
        setTheirs(all?.find((channel) => channel.id === stored?.id));
      }
      setError(failure);
    } finally {
      setSaving(false);
    }
  };
  const save = () =>
    run(async () => {
      const channel = await channelsApi(api).save(stored, document, secrets);
      show(channel);
      setSaved(true);
      queryClient.setQueryData<ChannelRecord[]>(channelsKey, (all) => [
        ...(all ?? []).filter((other) => other.id !== channel.id),
        channel,
      ]);
      void queryClient.invalidateQueries({ queryKey: channelsKey });
      if (stored === undefined) {
        navigate(`${notificationsRoot}/channels/${channel.id}`);
      }
    });
  // What was typed stays until its author decides: a typed password cannot be read from anywhere again.
  const reload = (keep: boolean) => {
    if (theirs === undefined || stored === undefined) {
      return;
    }
    const mine = withMyChanges(stored.document, document, theirs.document);
    const typed = secrets;
    show(theirs);
    if (keep) {
      setDocument(mine);
      setSecrets(typed);
    }
  };
  const remove = () =>
    run(async () => {
      if (stored !== undefined) {
        await channelsApi(api).remove(stored.id);
        void queryClient.invalidateQueries({ queryKey: channelsKey });
        navigate(notificationsRoot);
      }
    });

  return (
    <div className="flex flex-col gap-4" data-testid="channel-editor">
      {props.canEdit ? (
        <div role="toolbar" aria-label={t('config.editor.toolbar')} className="flex items-center gap-2">
          <button type="button" className={primaryButtonClass} disabled={!dirty || saving} onClick={() => void save()}>
            {t('form.save')}
          </button>
          <button
            type="button"
            className={buttonClass}
            disabled={!dirty || saving}
            onClick={() => {
              setDocument(stored?.document ?? newChannel(document.kind));
              setSecrets({});
              setError(undefined);
            }}
          >
            {t('config.editor.revert')}
          </button>
          {stored === undefined ? null : (
            <button
              type="button"
              className={buttonClass}
              disabled={saving}
              onClick={() => {
                setDeleting(true);
              }}
            >
              {t('config.editor.delete')}
            </button>
          )}
          {dirty ? <span className="text-xs text-wp-text-muted">{t('config.editor.unsavedMark')}</span> : null}
        </div>
      ) : null}
      {saved && !dirty ? (
        <p role="status" className="text-sm">
          {t('config.editor.saved')}
        </p>
      ) : null}
      {error === undefined ? null : messages.length > 0 ? (
        <div role="alert" className="text-sm text-wp-state-alarm-fg">
          <p>{t('config.notifications.checkFields')}</p>
          <FieldProblems messages={messages.filter((m) => wholeParts.has(m.at)).map((m) => m.message)} />
        </div>
      ) : (
        <PageError error={error} />
      )}
      {error !== undefined && theirs !== undefined && stored !== undefined ? (
        <div role="group" aria-label={t('config.editor.conflict')} className="flex flex-wrap items-center gap-2">
          <button
            type="button"
            className={buttonClass}
            onClick={() => {
              reload(true);
            }}
          >
            {t('config.editor.merge')}
          </button>
          <button
            type="button"
            className={buttonClass}
            onClick={() => {
              reload(false);
            }}
          >
            {t('config.notifications.dropMine')}
          </button>
          <FieldDiff changes={shownChanges(channelChanges(stored.document, theirs.document))} />
        </div>
      ) : null}
      <fieldset ref={fields} disabled={!props.canEdit || saving} className="flex flex-col gap-4">
        {stored === undefined ? (
          <fieldset className="flex gap-4 text-sm">
            <legend className="font-medium">{t('config.notifications.kind')}</legend>
            {channelKinds.map((kind: ChannelKind) => (
              <label key={kind} className="flex items-center gap-1">
                <input
                  type="radio"
                  name="channel-kind"
                  checked={document.kind === kind}
                  onChange={() => {
                    setSecrets({});
                    setError(undefined);
                    setDocument({ ...newChannel(kind), instanceId: document.instanceId });
                  }}
                />
                {t(`config.notifications.kinds.${kind}`)}
              </label>
            ))}
          </fieldset>
        ) : null}
        {stored === undefined ? (
          <TextField
            form={form}
            at="/instanceId"
            label="instanceId"
            hint={t('config.notifications.instanceHint')}
            example="instance"
          />
        ) : null}
        <TickField form={form} at="/enabled" label="enabled" />
        <TickField form={form} at="/isDefault" label="isDefault" hint={t('config.notifications.defaultHint')} />
        <KindForm key={document.kind} kind={document.kind} form={form} />
        <QuotaForm kind={document.kind} form={form} />
      </fieldset>
      {stored !== undefined && props.canEdit ? <TestForm channel={stored} dirty={dirty} /> : null}
      {leaveQuestion}
      <ConfirmDialog
        open={deleting}
        onOpenChange={setDeleting}
        onConfirm={() => void remove()}
        title={t('config.notifications.deleteTitle', { name: document.instanceId })}
        description={t('config.notifications.deleteText')}
        confirmLabel={t('config.editor.delete')}
        isDestructive
      />
    </div>
  );
}

/**
 * `/config/notifications/channels/:id` (UIF §9.1): a channel with its limits and passwords. It is saved at once, not in a
 * draft: a draft can be read by others and never holds a password.
 */
export function ChannelEditorPage() {
  const t = useT('app');
  const { api } = useOperation();
  const id = useParams()['id'] ?? '';
  const view = usePermission(configPermissions.notificationsView).allowed;
  const canEdit = usePermission(configPermissions.notificationsEdit).allowed;
  const channels = useChannels(api, view);
  const isNew = id === 'new';
  const channel = channels.data?.find((c) => c.id === id);
  return (
    <ConfigPage
      path={`${notificationsRoot}/channels/${id}`}
      title={channel?.document.instanceId ?? t(`config.notifications.${isNew ? 'newChannel' : 'channel'}`)}
      error={channels.error ?? undefined}
    >
      {channels.data === undefined ? null : channel === undefined && !isNew ? (
        <p role="alert">{t('config.notifications.gone')}</p>
      ) : (
        <Editor key={id} channel={channel} canEdit={canEdit} />
      )}
    </ConfigPage>
  );
}
