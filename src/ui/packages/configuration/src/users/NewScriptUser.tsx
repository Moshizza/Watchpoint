import { ApiError } from '@watchpoint/api-client';
import { useMutation, useQueryClient } from '@tanstack/react-query';
import { useT } from '@watchpoint/i18n';
import { useTabs } from '@watchpoint/operation';
import { useId, useState } from 'react';
import { FieldProblems } from '../forms/ObjectEditor.tsx';
import { PageError } from '../shared/ConfigPage.tsx';
import { buttonClass, Dialog, primaryButtonClass } from '../shared/Dialog.tsx';
import { useCodeText } from '../shared/problems.ts';
import { usersKeys } from './queries.ts';
import { useUsersApi } from './usersApi.ts';

const fieldClass = 'rounded border border-wp-border bg-wp-surface px-2 py-1 text-sm';

/** Makes a user that automations act as (UIF §10): a name and a login; its rights are given next, on its own page. */
export function NewScriptUser(props: { onClose: () => void }) {
  const t = useT('app');
  const codeText = useCodeText();
  const api = useUsersApi();
  const { navigate } = useTabs();
  const queryClient = useQueryClient();
  const id = useId();
  const [name, setName] = useState('');
  const [login, setLogin] = useState('');
  const create = useMutation({
    mutationFn: () => api.createScriptUser({ displayName: name.trim(), login: login.trim() }),
    onSuccess: async (created) => {
      await queryClient.invalidateQueries({ queryKey: usersKeys.users });
      props.onClose();
      navigate(`/config/users/${encodeURIComponent(created.id)}?tab=rights`);
    },
  });
  const fieldErrors = create.error instanceof ApiError ? create.error.fieldErrors : [];
  const problems = (path: string) =>
    fieldErrors.filter((error) => error.path === path).map((error) => codeText(error.code, error.args));
  const field = (path: string, label: string, value: string, set: (text: string) => void, hint?: string) => {
    const messages = problems(path);
    const described = [
      hint === undefined ? '' : `${id}${path}-hint`,
      messages.length === 0 ? '' : `${id}${path}-problems`,
    ];
    return (
      <div className="flex flex-col gap-1 text-sm">
        <label htmlFor={id + path}>{label}</label>
        <input
          id={id + path}
          className={fieldClass}
          value={value}
          autoComplete="off"
          aria-invalid={messages.length > 0}
          aria-describedby={described.filter((part) => part !== '').join(' ') || undefined}
          onChange={(event) => {
            set(event.target.value);
            create.reset();
          }}
        />
        {hint === undefined ? null : (
          <span id={`${id}${path}-hint`} className="text-xs text-wp-text-muted">
            {hint}
          </span>
        )}
        <FieldProblems id={`${id}${path}-problems`} messages={messages} />
      </div>
    );
  };
  return (
    <Dialog title={t('config.users.script.new')} onClose={props.onClose} testId="new-script-user">
      <form
        className="flex flex-col gap-3"
        onSubmit={(event) => {
          event.preventDefault();
          create.mutate();
        }}
      >
        <p className="text-sm">{t('config.users.script.hint')}</p>
        {create.error === null || problems('/login').length + problems('/displayName').length > 0 ? null : (
          <PageError error={create.error} />
        )}
        {field('/displayName', t('config.users.script.name'), name, setName)}
        {field('/login', t('config.users.script.login'), login, setLogin, t('config.users.script.loginHint'))}
        <div className="flex justify-end gap-2">
          <button type="button" className={buttonClass} onClick={props.onClose}>
            {t('config.users.script.cancel')}
          </button>
          <button
            type="submit"
            className={primaryButtonClass}
            disabled={name.trim() === '' || login.trim() === '' || create.isPending}
          >
            {t('config.users.script.create')}
          </button>
        </div>
      </form>
    </Dialog>
  );
}
