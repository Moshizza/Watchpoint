import { ConfirmDialog } from '@watchpoint/ui';
import { useId, useRef, useState, type ReactNode } from 'react';
import { CommandForm, hasParameters, parameterDefaults } from './CommandForm.tsx';
import { commandKey, commandParameterKey, type AvailableCommand } from './model.ts';
import { StepUpDialog } from './StepUpDialog.tsx';
import { translateOr, useOperationText } from './text.ts';

/** Whether running the command asks for a reason (critical risk, or the server says so). */
export function reasonRequired(available: AvailableCommand): boolean {
  return available.requiresReason || available.effectiveRisk === 'critical';
}

/** The risks, lowest first. */
const riskOrder: readonly AvailableCommand['effectiveRisk'][] = ['normal', 'sensitive', 'critical'];

/** What running the command with these arguments requires: the command's own needs and those its values add. */
export function requirementsFor(available: AvailableCommand, args: Record<string, unknown>): AvailableCommand {
  return (available.byArgument ?? [])
    .filter((raised) => String(args[raised.argument]) === raised.value)
    .reduce<AvailableCommand>(
      (needs, raised) => ({
        ...needs,
        effectiveRisk:
          riskOrder.indexOf(raised.effectiveRisk) > riskOrder.indexOf(needs.effectiveRisk)
            ? raised.effectiveRisk
            : needs.effectiveRisk,
        requiresReason: needs.requiresReason || raised.requiresReason,
        requiresStepUp: needs.requiresStepUp || raised.requiresStepUp,
        requiresApproval: needs.requiresApproval || raised.requiresApproval,
      }),
      available,
    );
}

/** What the prompt collected before sending. */
export interface CommandSubmission {
  arguments: Record<string, unknown>;
  reason?: string;
  stepUpToken?: string;
}

type Phase = 'idle' | 'parameters' | 'confirm' | 'stepUp';

/**
 * The steps before a command is sent (UIO §10.1), shared by single and bulk commands: parameters form with defaults,
 * confirmation by risk (sensitive: optional reason; critical: mandatory reason) naming the target, then step-up when
 * required. `start()` begins; `element` renders the current step.
 */
export function useCommandPrompt(
  available: AvailableCommand | undefined,
  target: string,
  onSubmit: (submission: CommandSubmission) => void,
  /** Of a button that fixes arguments or adds words to the confirmation (a plan's command button). */
  fixed: { readonly preset?: Readonly<Record<string, unknown>>; readonly note?: string } = {},
): { start: () => void; element: ReactNode } {
  const { t, commandName, argumentText } = useOperationText();
  const reasonId = useId();
  const [phase, setPhase] = useState<Phase>('idle');
  const [values, setValues] = useState<Record<string, unknown>>({});
  const [reason, setReason] = useState('');
  // ConfirmDialog closes itself after onConfirm: that close must not count as a cancel.
  const confirmed = useRef(false);
  /** What started it: the form in between is gone when the confirmation closes. */
  const origin = useRef<HTMLElement>(null);

  const reset = () => {
    setPhase('idle');
    setReason('');
  };

  if (available === undefined) {
    return { start: () => undefined, element: null };
  }

  const name = commandName(available.command);
  const needs = requirementsFor(available, values);
  const needsReason = reasonRequired(needs);

  const submit = (args: Record<string, unknown>, stepUpToken?: string) => {
    const trimmed = reason.trim();
    reset();
    onSubmit({
      arguments: args,
      ...(trimmed === '' ? {} : { reason: trimmed }),
      ...(stepUpToken === undefined ? {} : { stepUpToken }),
    });
  };

  const afterParameters = (given: Record<string, unknown>) => {
    const args = { ...given, ...fixed.preset };
    setValues(args);
    const asked = requirementsFor(available, args);
    // Words of the plan's author are there to be read before anything is sent.
    const unasked = asked.effectiveRisk === 'normal' && fixed.note === undefined;
    if (unasked && !reasonRequired(asked) && !asked.requiresStepUp) {
      submit(args);
    } else {
      setPhase('confirm');
    }
  };

  const start = () => {
    origin.current = document.activeElement instanceof HTMLElement ? document.activeElement : null;
    const defaults = { ...parameterDefaults(available), ...fixed.preset };
    setValues(defaults);
    // Nothing is asked for when the button fixes every argument.
    const open = Object.keys(available.parameters.properties ?? {}).some((name) => !(name in (fixed.preset ?? {})));
    if (hasParameters(available) && open) {
      setPhase('parameters');
    } else {
      afterParameters(defaults);
    }
  };

  const standard = translateOr(
    t,
    commandKey(available.command, 'confirm'),
    t('commands.confirmFallback', { command: name, device: target }),
  );
  // The command and device are named whatever the plan's author wrote.
  const confirmText = fixed.note === undefined ? standard : `${fixed.note} — ${name}, ${target}. ${standard}`;

  // What the button fixes is sent whatever a field would say, so it is told and not asked.
  const preset = Object.entries(fixed.preset ?? {});
  const told =
    preset.length === 0 ? null : (
      <ul className="text-sm">
        {preset.map(([key, value]) => (
          <li key={key}>
            {translateOr(t, commandParameterKey(available.command, key), key)}:{' '}
            {argumentText(available.command, key, available.parameters.properties?.[key], value)}
          </li>
        ))}
      </ul>
    );
  /** Worked out when the form is shown: a button is drawn for every command of a device. */
  const openFields = () => ({
    command: available.command,
    parameters: {
      ...available.parameters,
      properties: Object.fromEntries(
        Object.entries(available.parameters.properties ?? {}).filter(([key]) => !(key in (fixed.preset ?? {}))),
      ),
    },
  });

  const element = (
    <>
      {phase === 'parameters' ? (
        <div data-testid="command-parameters" className="flex flex-col gap-2 p-3 rounded border border-wp-border">
          {told}
          <CommandForm available={openFields()} values={values} onChange={setValues} />
          <div className="flex justify-end gap-2">
            <button type="button" onClick={reset} className="px-3 py-1 text-sm cursor-pointer">
              {t('dialog.cancel')}
            </button>
            <button
              type="button"
              data-testid="command-parameters-send"
              onClick={() => afterParameters(values)}
              className="px-3 py-1 text-sm rounded bg-wp-state-normal text-white cursor-pointer"
            >
              {t('commands.send')}
            </button>
          </div>
        </div>
      ) : null}

      <ConfirmDialog
        open={phase === 'confirm'}
        returnFocusTo={() => origin.current}
        onOpenChange={(open) => {
          if (!open && !confirmed.current) {
            reset();
          }
          confirmed.current = false;
        }}
        onConfirm={() => {
          confirmed.current = true;
          if (needs.requiresStepUp) {
            setPhase('stepUp');
          } else {
            submit(values);
          }
        }}
        title={t('commands.confirmTitle', { command: name, device: target })}
        description={confirmText}
        isDestructive={needs.effectiveRisk === 'critical'}
        confirmDisabled={needsReason && reason.trim() === ''}
      >
        <div className="flex flex-col gap-1.5">
          {told}
          {needs.effectiveRisk === 'critical' ? (
            <p className="text-xs text-wp-state-alarm">{t('commands.critical')}</p>
          ) : null}
          <label htmlFor={reasonId} className="text-sm font-medium">
            {needsReason ? t('commands.reason') : t('commands.reasonOptional')}
          </label>
          <textarea
            id={reasonId}
            data-testid="command-reason"
            required={needsReason}
            value={reason}
            onChange={(e) => setReason(e.target.value)}
            rows={2}
            className="px-2 py-1 rounded border border-wp-border bg-wp-bg text-sm"
          />
          {needsReason && reason.trim() === '' ? (
            <span className="text-xs text-wp-text-muted">{t('commands.reasonRequired')}</span>
          ) : null}
        </div>
      </ConfirmDialog>

      <StepUpDialog open={phase === 'stepUp'} onCancel={reset} onVerified={(token) => submit(values, token)} />
    </>
  );
  return { start, element };
}
