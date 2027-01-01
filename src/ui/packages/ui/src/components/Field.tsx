import { useT } from '@watchpoint/i18n';
import { ChevronDown, CircleX, Eye, EyeOff } from 'lucide-react';
import { createContext, use, useId, useState, type ComponentProps, type ReactNode } from 'react';
import { cn, focusRing } from '../utils.ts';
import { IconButton } from './Button.tsx';

interface FieldState {
  id: string;
  labelId: string;
  describedBy: string | undefined;
  invalid: boolean;
  required: boolean;
}

/** What the `Field` around a control says to it. A part with several controls, or with a popup, gives them `undefined`: one of them has the id. */
export const FieldContext = createContext<FieldState | undefined>(undefined);

export interface FieldProps {
  label: ReactNode;
  children: ReactNode;
  /** A sentence that helps to fill it in. */
  hint?: ReactNode;
  /** What is wrong with the value; the control is then marked and says it too. */
  error?: ReactNode;
  required?: boolean;
  /** The id of the control, where a test or a link needs a fixed one. */
  id?: string;
  className?: string;
}

/** A label, its control, a hint and an error. The control inside is tied to them by itself. */
export function Field({ label, children, hint, error, required = false, id, className }: FieldProps) {
  const own = useId();
  const controlId = id ?? own;
  const hasError = error !== undefined && error !== null && error !== '' && error !== false;
  const hintId = hint === undefined ? undefined : `${controlId}-hint`;
  const errorId = hasError ? `${controlId}-error` : undefined;
  const describedBy = [errorId, hintId].filter((part) => part !== undefined).join(' ') || undefined;
  return (
    <FieldContext value={{ id: controlId, labelId: `${controlId}-label`, describedBy, invalid: hasError, required }}>
      <div className={cn('flex min-w-0 flex-col gap-1.5 text-sm', className)}>
        <label id={`${controlId}-label`} htmlFor={controlId} className="font-semibold">
          {label}
          {required && <span aria-hidden="true">{' *'}</span>}
        </label>
        {children}
        {/* Always there, so that a new error is read out. */}
        <div aria-live="polite" className="empty:-mt-1.5">
          {hasError && (
            <p id={errorId} className="flex items-start gap-1.5 font-semibold">
              <CircleX className="mt-0.5 size-4 shrink-0" aria-hidden="true" />
              <span>{error}</span>
            </p>
          )}
        </div>
        {hint !== undefined && (
          <p id={hintId} className="text-wp-text-muted">
            {hint}
          </p>
        )}
      </div>
    </FieldContext>
  );
}

interface Described {
  id?: string | undefined;
  'aria-describedby'?: string | undefined;
  'aria-invalid'?: ComponentProps<'input'>['aria-invalid'];
  'aria-required'?: ComponentProps<'input'>['aria-required'];
}

/** What a control takes from the `Field` around it; its own values come first. */
export function useField(props: Described) {
  const field = use(FieldContext);
  return {
    id: props.id ?? field?.id,
    'aria-describedby': props['aria-describedby'] ?? field?.describedBy,
    'aria-invalid': props['aria-invalid'] ?? (field?.invalid === true ? true : undefined),
    'aria-required': props['aria-required'] ?? (field?.required === true ? true : undefined),
  };
}

export type ControlSize = 'md' | 'sm';

const box = [
  'flex w-full items-center rounded border border-wp-control bg-wp-surface text-sm text-wp-text has-disabled:opacity-60',
  // A thicker line without a change of the size.
  'has-aria-invalid:border-wp-text has-aria-invalid:inset-ring has-aria-invalid:inset-ring-wp-text',
  // Of a date field one of its parts has the focus, its button too, so not `:focus-visible`.
  'has-[>:is(input,textarea):focus-within,>select:focus-visible]:outline-2 has-[>:is(input,textarea):focus-within,>select:focus-visible]:outline-offset-2',
  'has-[>:is(input,textarea):focus-within,>select:focus-visible]:outline-wp-accent',
];
/** The padding is the control's: a click anywhere in the box is in it. */
const bare =
  'min-w-0 flex-1 bg-transparent ps-3 pe-3 outline-none placeholder:text-wp-text-muted disabled:cursor-not-allowed';
const height = { md: 'py-2.5', sm: 'py-1.25' };

export interface TextInputProps extends Omit<ComponentProps<'input'>, 'size'> {
  size?: ControlSize;
  /** A sign or a word in the field, before the text (a magnifier). */
  before?: ReactNode;
  /** After it (a unit, a small button). */
  after?: ReactNode;
}

/** One line of text, and every other `type` that is written: number, date, time, e-mail, search. */
export function TextInput({ size = 'md', before, after, className, ...rest }: TextInputProps) {
  const field = useField(rest);
  return (
    <span className={cn(box, className)}>
      {before !== undefined && <span className="flex ps-3 text-wp-text-muted [&>svg]:size-4">{before}</span>}
      <input type="text" {...rest} {...field} className={cn(bare, height[size])} />
      {after !== undefined && <span className="flex items-center pe-1.5 text-wp-text-muted">{after}</span>}
    </span>
  );
}

/** A password or another secret, with a button that shows it. */
export function PasswordInput(props: Omit<TextInputProps, 'type' | 'after'>) {
  const t = useT('app');
  const [shown, setShown] = useState(false);
  return (
    <TextInput
      {...props}
      type={shown ? 'text' : 'password'}
      after={
        <IconButton
          label={shown ? t('signIn.hidePassword') : t('signIn.showPassword')}
          variant="quiet"
          size="sm"
          disabled={props.disabled}
          onClick={() => setShown(!shown)}
        >
          {shown ? <EyeOff aria-hidden="true" /> : <Eye aria-hidden="true" />}
        </IconButton>
      }
    />
  );
}

/** Text of several lines. */
export function TextArea({ className, rows = 3, ...rest }: ComponentProps<'textarea'>) {
  const field = useField(rest);
  return (
    <span className={cn(box, className)}>
      <textarea rows={rows} {...rest} {...field} className={cn(bare, 'py-2')} />
    </span>
  );
}

export interface SelectProps extends Omit<ComponentProps<'select'>, 'size' | 'multiple'> {
  size?: ControlSize;
}

/**
 * One choice of a list, with `<option>` as its children. It is the browser's own control, so keyboard, touch and screen readers work as
 * everywhere else; `skins.css` draws its open list in the colours of the skin where the browser allows it.
 */
export function Select({ size = 'md', className, children, ...rest }: SelectProps) {
  const field = useField(rest);
  return (
    <span className={cn(box, 'relative', className)}>
      <select
        {...rest}
        {...field}
        // Of one without words (nothing chosen yet) the padding alone would be left.
        className={cn(
          bare,
          height[size],
          size === 'md' ? 'min-h-10' : 'min-h-7.5',
          'wp-select cursor-pointer appearance-none truncate pe-9!',
        )}
      >
        {children}
      </select>
      <ChevronDown
        className="pointer-events-none absolute end-3 size-4 shrink-0 text-wp-text-muted"
        aria-hidden="true"
      />
    </span>
  );
}

/** Some of a list that stays open, with `<option>` as its children; the keys are the browser's own. */
export function ListBox({ rows, className, children, ...rest }: Omit<SelectProps, 'size'> & { rows: number }) {
  const field = useField(rest);
  return (
    <span className={cn(box, 'overflow-hidden', className)}>
      <select
        multiple
        size={rows}
        {...rest}
        {...field}
        className={cn(
          bare,
          'p-1 [&>option]:rounded-sm [&>option]:p-1',
          // The browser keeps its grey as the colour of a chosen row, but not as a picture over it.
          '[&>option:checked]:bg-[image:linear-gradient(var(--wp-selected),var(--wp-selected))]',
        )}
      >
        {children}
      </select>
    </span>
  );
}

/** A file from this machine; the browser shows its name beside the button. */
export function FileInput({ className, ...rest }: Omit<ComponentProps<'input'>, 'type' | 'size'>) {
  const field = useField(rest);
  return (
    <input
      type="file"
      {...rest}
      {...field}
      className={cn(
        'w-full cursor-pointer rounded text-sm text-wp-text-muted disabled:cursor-not-allowed disabled:opacity-50',
        'file:me-3 file:min-h-10.5 file:cursor-pointer file:rounded-button file:border file:border-solid file:border-wp-control',
        'file:bg-wp-surface-raised file:px-4 file:font-semibold file:text-wp-text hover:file:bg-wp-selected',
        focusRing,
        className,
      )}
    />
  );
}

/** A colour the user picks, for something drawn on a plan. */
export function ColorInput({ className, ...rest }: Omit<ComponentProps<'input'>, 'type' | 'size'>) {
  const field = useField(rest);
  return (
    <input
      type="color"
      {...rest}
      {...field}
      className={cn(
        'h-10.5 w-14 cursor-pointer rounded border border-wp-control bg-wp-surface p-1 disabled:cursor-not-allowed disabled:opacity-50',
        focusRing,
        className,
      )}
    />
  );
}

/** A value between two ends where about right is enough; where the number counts, `TextInput type="number"` beside it. */
export function Slider({ className, ...rest }: Omit<ComponentProps<'input'>, 'type' | 'size'>) {
  const field = useField(rest);
  return (
    <input
      type="range"
      {...rest}
      {...field}
      className={cn(
        'h-8 w-full cursor-pointer rounded accent-wp-accent disabled:cursor-not-allowed disabled:opacity-50',
        focusRing,
        className,
      )}
    />
  );
}
