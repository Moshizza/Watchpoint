import { ApiError } from '@watchpoint/api-client';
import { useMutation, useQueryClient } from '@tanstack/react-query';
import { useT } from '@watchpoint/i18n';
import { useTabs } from '@watchpoint/operation';
import { Button, TextInput } from '@watchpoint/ui';
import { useState } from 'react';
import { ProblemField } from '../registry/fields.tsx';
import { PageError } from '../shared/ConfigPage.tsx';
import { Dialog } from '../shared/Dialog.tsx';
import { useCodeText } from '../shared/problems.ts';
import { usersKeys } from './queries.ts';
import { useUsersApi } from './usersApi.ts';

/** Makes a user that automations act as (UIF §10): a name and a login; its rights are given next, on its own page. */
export function NewScriptUser(props: { onClose: () => void }) {
  const t = useT('app');
  const codeText = useCodeText();
  const api = useUsersApi();
  const { navigate } = useTabs();
  const queryClient = useQueryClient();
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
    return (
      <ProblemField label={label} hint={hint} messages={problems(path)}>
        <TextInput
          value={value}
          autoComplete="off"
          onChange={(event) => {
            set(event.target.value);
            create.reset();
          }}
        />
      </ProblemField>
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
          <Button onClick={props.onClose}>{t('config.users.script.cancel')}</Button>
          <Button
            type="submit"
            variant="primary"
            disabled={name.trim() === '' || login.trim() === '' || create.isPending}
          >
            {t('config.users.script.create')}
          </Button>
        </div>
      </form>
    </Dialog>
  );
}
