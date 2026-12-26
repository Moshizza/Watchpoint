import type { SignInResult } from '@watchpoint/api-client';
import { ChangePasswordStep } from './ChangePasswordStep.tsx';
import { SecondFactorSetup } from './SecondFactorSetup.tsx';
import { SecondFactorStep } from './SecondFactorStep.tsx';

/** A sign-in with the right password that still asks for something. */
export type PendingSignIn = Exclude<SignInResult, { status: 'signed' }>;

/** What a sign-in asks for after the password (spec UIO §4.1). `onDone` may give the next step. */
export function SignInStep(props: {
  step: PendingSignIn;
  onDone(result: SignInResult): void;
  /** The time or the attempts of the step are used up. */
  onOver(): void;
  onCancel(): void;
}) {
  const { step, onDone, onOver, onCancel } = props;
  switch (step.status) {
    case 'changePassword':
      return <ChangePasswordStep changeToken={step.changeToken} onDone={onDone} />;
    case 'mfa':
      return (
        <SecondFactorStep
          mfaToken={step.mfaToken}
          methods={step.methods}
          onDone={onDone}
          onOver={onOver}
          onCancel={onCancel}
        />
      );
    case 'mfaEnrolment':
      return (
        <SecondFactorSetup enrolmentToken={step.enrolmentToken} onDone={onDone} onOver={onOver} onCancel={onCancel} />
      );
  }
}
