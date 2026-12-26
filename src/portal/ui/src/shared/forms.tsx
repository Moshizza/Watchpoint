import { getI18n, useT } from '@watchpoint/i18n';
import { cn } from '@watchpoint/ui';
import {
  type ButtonHTMLAttributes,
  type InputHTMLAttributes,
  type ReactNode,
  type SelectHTMLAttributes,
  type TextareaHTMLAttributes,
  useId,
  useRef,
  useState,
} from 'react';
import { PortalError } from '../api.ts';

const field =
  'w-full rounded-md border border-wp-border bg-wp-bg px-3 py-2 text-wp-text focus-visible:outline-2 focus-visible:outline-offset-1 focus-visible:outline-wp-accent';

export function Field({
  label,
  hint,
  ...input
}: { label: string; hint?: string | undefined } & Omit<InputHTMLAttributes<HTMLInputElement>, 'id' | 'className'>) {
  const id = useId();
  return (
    <div className="flex flex-col gap-1">
      <label htmlFor={id} className="text-sm font-medium">
        {label}
      </label>
      <input id={id} className={field} aria-describedby={hint === undefined ? undefined : `${id}-hint`} {...input} />
      {hint !== undefined && (
        <p id={`${id}-hint`} className="text-sm text-wp-text-muted">
          {hint}
        </p>
      )}
    </div>
  );
}

export function TextArea({
  label,
  ...area
}: { label: string } & Omit<TextareaHTMLAttributes<HTMLTextAreaElement>, 'id' | 'className'>) {
  const id = useId();
  return (
    <div className="flex flex-col gap-1">
      <label htmlFor={id} className="text-sm font-medium">
        {label}
      </label>
      <textarea id={id} className={field} dir="auto" {...area} />
    </div>
  );
}

export function Checkbox({
  label,
  checked,
  onChange,
}: {
  label: string;
  checked: boolean;
  onChange: (checked: boolean) => void;
}) {
  return (
    <label className="flex items-center gap-2">
      <input type="checkbox" checked={checked} onChange={(event) => onChange(event.target.checked)} />
      {label}
    </label>
  );
}

export function Choice({
  label,
  children,
  ...select
}: { label: string; children: ReactNode } & Omit<SelectHTMLAttributes<HTMLSelectElement>, 'id' | 'className'>) {
  const id = useId();
  return (
    <div className="flex flex-col gap-1">
      <label htmlFor={id} className="text-sm font-medium">
        {label}
      </label>
      <select id={id} className={field} {...select}>
        {children}
      </select>
    </div>
  );
}

export function Button({
  look = 'main',
  ...button
}: { look?: 'main' | 'quiet' | 'danger' } & Omit<ButtonHTMLAttributes<HTMLButtonElement>, 'className'>) {
  return (
    <button
      type="button"
      className={cn(
        'cursor-pointer rounded-md border px-4 py-2 font-medium disabled:cursor-default disabled:opacity-60',
        'focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-wp-accent',
        look === 'main' && 'border-wp-accent bg-wp-accent text-wp-accent-fg',
        look === 'quiet' && 'border-wp-border bg-wp-surface text-wp-text',
        look === 'danger' && 'border-wp-state-alarm bg-wp-state-alarm-bg text-wp-state-alarm-fg',
      )}
      {...button}
    />
  );
}

/** What went wrong, in the person's language. */
export function errorText(error: unknown): string {
  const code = error instanceof PortalError ? error.code : 'page.failed';
  const i18n = getI18n();
  return i18n.t(i18n.exists(`errors:${code}`) ? `errors:${code}` : 'errors:page.failed');
}

export function Problem({ error }: { error: unknown }) {
  useT(); // shows the text again when the language changes
  return (
    <p
      role="alert"
      className="rounded-md border border-wp-state-alarm bg-wp-state-alarm-bg px-3 py-2 text-wp-state-alarm-fg"
    >
      {errorText(error)}
    </p>
  );
}

export function Done({ children }: { children: ReactNode }) {
  return (
    <p
      role="status"
      className="rounded-md border border-wp-state-normal bg-wp-state-normal-bg px-3 py-2 text-wp-state-normal-fg"
    >
      {children}
    </p>
  );
}

/** Runs a change once at a time and keeps its refusal. */
export function useAction(): { busy: boolean; error: unknown; run: (work: () => Promise<void>) => Promise<void> } {
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<unknown>();
  const running = useRef(false);
  return {
    busy,
    error,
    async run(work) {
      if (running.current) {
        return;
      }
      running.current = true;
      setBusy(true);
      setError(undefined);
      try {
        await work();
      } catch (cause) {
        setError(cause);
      } finally {
        running.current = false;
        setBusy(false);
      }
    },
  };
}
