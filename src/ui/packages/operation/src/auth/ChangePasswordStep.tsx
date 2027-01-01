import { Button, Field, PasswordInput } from '@watchpoint/ui';
import type { SignInResult } from '@watchpoint/api-client';
import { useT } from '@watchpoint/i18n';
import { type FormEvent, useState } from 'react';
import { useOperation } from '../app/context.tsx';
import { useErrorText, type ErrorText } from '../shared/errors.ts';

/** Second sign-in step when the password must change; shows the policy errors of the server (spec UIO §4.1). */
export function ChangePasswordStep(props: { changeToken: string; onDone(result: SignInResult): void }) {
  const t = useT('app');
  const { auth } = useOperation();
  const errorText = useErrorText();
  const [next, setNext] = useState('');
  const [confirm, setConfirm] = useState('');
  const [error, setError] = useState<ErrorText>();
  const [mismatch, setMismatch] = useState(false);

  const submit = async (event: FormEvent) => {
    event.preventDefault();
    setMismatch(next !== confirm);
    if (next !== confirm) {
      return;
    }
    setError(undefined);
    try {
      props.onDone(await auth.changePassword(props.changeToken, next));
    } catch (cause) {
      setError(errorText(cause));
    }
  };

  return (
    <form
      className="flex flex-col gap-4"
      onSubmit={(event) => {
        void submit(event);
      }}
    >
      <h2 className="font-semibold">{t('changePassword.title')}</h2>
      <Field label={t('changePassword.newPassword')}>
        <PasswordInput
          autoComplete="new-password"
          value={next}
          aria-describedby="password-errors"
          onChange={(event) => {
            setNext(event.target.value);
          }}
        />
      </Field>
      <Field label={t('changePassword.confirm')}>
        <PasswordInput
          autoComplete="new-password"
          value={confirm}
          onChange={(event) => {
            setConfirm(event.target.value);
          }}
        />
      </Field>
      <ul id="password-errors" role="alert" className="flex flex-col gap-1 text-sm text-wp-state-fault-fg empty:hidden">
        {mismatch && <li>{t('changePassword.mismatch')}</li>}
        {error && error.fields.length === 0 && <li>{error.title}</li>}
        {error?.fields.map((field) => (
          <li key={`${field.path}:${field.message}`}>{field.message}</li>
        ))}
      </ul>
      <Button type="submit" variant="primary">
        {t('changePassword.submit')}
      </Button>
    </form>
  );
}
