import { ConfirmDialog } from '@watchpoint/ui';
import { useId, useRef, useState } from 'react';
import { useStepUp } from './hooks.ts';
import { useOperationText } from './text.ts';

export interface StepUpDialogProps {
  open: boolean;
  onCancel: () => void;
  /** Called with the single-use step-up token (IDN §10) once the factor is accepted. */
  onVerified: (stepUpToken: string) => void;
  /** Why it is asked; by default, for a command. */
  description?: string;
}

/**
 * Re-authentication before a critical command (UIO §10.1, IDN §10) or a publish that asks for it (UIF §5.4): password or authenticator code. A wrong factor
 * keeps the dialog open with the translated error. Passkeys come with the M3 MFA UI.
 */
export function StepUpDialog({ open, onCancel, onVerified, description }: StepUpDialogProps) {
  const { t, errorText } = useOperationText();
  const stepUp = useStepUp();
  const inputId = useId();
  const [factor, setFactor] = useState<'password' | 'totp'>('password');
  const [secret, setSecret] = useState('');
  const confirming = useRef(false);

  const close = () => {
    setSecret('');
    stepUp.reset();
    onCancel();
  };

  const verify = () => {
    confirming.current = true;
    stepUp.mutate(
      { body: factor === 'password' ? { password: secret } : { totp: secret } },
      {
        onSuccess: (proof) => {
          setSecret('');
          onVerified(proof.stepUpToken);
        },
      },
    );
  };

  return (
    <ConfirmDialog
      open={open}
      onOpenChange={(next) => {
        if (!next && !confirming.current) {
          close();
        }
        confirming.current = false;
      }}
      onConfirm={verify}
      title={t('commands.stepUp.title')}
      description={description ?? t('commands.stepUp.description')}
      confirmLabel={t('commands.stepUp.verify')}
      confirmDisabled={secret === '' || stepUp.isPending}
    >
      <div className="flex flex-col gap-1.5" data-testid="step-up">
        <label htmlFor={inputId} className="text-sm font-medium">
          {factor === 'password' ? t('commands.stepUp.password') : t('commands.stepUp.totp')}
        </label>
        <input
          id={inputId}
          data-testid="step-up-secret"
          type={factor === 'password' ? 'password' : 'text'}
          inputMode={factor === 'password' ? 'text' : 'numeric'}
          autoComplete={factor === 'password' ? 'current-password' : 'one-time-code'}
          value={secret}
          onChange={(e) => setSecret(e.target.value)}
          className="px-2 py-1 rounded border border-wp-border bg-wp-bg text-sm"
        />
        <button
          type="button"
          data-testid="step-up-factor"
          onClick={() => {
            setSecret('');
            setFactor(factor === 'password' ? 'totp' : 'password');
          }}
          className="self-start text-xs underline cursor-pointer"
        >
          {factor === 'password' ? t('commands.stepUp.useTotp') : t('commands.stepUp.usePassword')}
        </button>
        {stepUp.error ? (
          <span role="alert" data-testid="step-up-error" className="text-xs text-wp-state-alarm">
            {errorText(stepUp.error)}
          </span>
        ) : null}
      </div>
    </ConfirmDialog>
  );
}
