import { Check, Minus } from 'lucide-react';
import { useEffect, useId, useRef, type ComponentProps, type ReactNode } from 'react';
import { cn, focusRing } from '../utils.ts';
import { useField } from './Field.tsx';

interface OptionProps extends Omit<ComponentProps<'input'>, 'type' | 'size' | 'children'> {
  /** The words beside it, which belong to it; without them it needs an `aria-label`. */
  children?: ReactNode;
  hint?: ReactNode;
}

const mark = [
  'peer size-5.5 shrink-0 cursor-pointer appearance-none border-2 border-wp-control bg-wp-surface',
  'checked:bg-wp-primary indeterminate:bg-wp-primary disabled:cursor-not-allowed disabled:opacity-50',
  focusRing,
];

/** The control and its words: both take the click. */
function Option({ control, hint, children, className }: Pick<OptionProps, 'hint' | 'className'> & Labelled) {
  if (children === undefined) {
    return <span className={cn('inline-flex', className)}>{control(undefined)}</span>;
  }
  return <LabelledOption {...{ control, hint, className }}>{children}</LabelledOption>;
}

interface Labelled {
  control: (describedBy: string | undefined) => ReactNode;
  children?: ReactNode;
}

function LabelledOption({ control, hint, children, className }: Pick<OptionProps, 'hint' | 'className'> & Labelled) {
  const hintId = useId();
  return (
    <span className={cn('inline-flex min-w-0 flex-col text-sm', className)}>
      <label className="inline-flex min-h-8 cursor-pointer items-center gap-2.5 has-disabled:cursor-not-allowed">
        {control(hint === undefined ? undefined : hintId)}
        <span className="min-w-0">{children}</span>
      </label>
      {hint !== undefined && (
        <span id={hintId} className="ps-8 text-wp-text-muted">
          {hint}
        </span>
      )}
    </span>
  );
}

export interface CheckboxProps extends OptionProps {
  /** Some of what it stands for is chosen, not all. */
  indeterminate?: boolean;
}

/** Yes or no, taken over when the form is saved; its words are its children, or the label of the `Field` around it. For something that works at once: `Switch`. */
export function Checkbox({ indeterminate = false, hint, children, className, ...rest }: CheckboxProps) {
  const input = useRef<HTMLInputElement>(null);
  const field = useField(rest);
  useEffect(() => {
    if (input.current !== null) {
      input.current.indeterminate = indeterminate;
    }
  }, [indeterminate]);
  return (
    <Option
      hint={hint}
      className={className}
      control={(describedBy) => (
        <span className="relative inline-flex">
          <input
            ref={input}
            type="checkbox"
            {...rest}
            {...(children === undefined ? field : { 'aria-describedby': describedBy })}
            className={cn(mark, 'rounded-sm')}
          />
          {[
            { Icon: Check, seen: 'peer-checked:block peer-indeterminate:hidden' },
            { Icon: Minus, seen: 'peer-indeterminate:block' },
          ].map(({ Icon, seen }) => (
            <Icon
              key={seen}
              className={cn(
                'pointer-events-none absolute inset-0 m-auto hidden size-4 stroke-3 text-wp-primary-fg',
                seen,
              )}
              aria-hidden="true"
            />
          ))}
        </span>
      )}
    >
      {children}
    </Option>
  );
}

/** One of several; radios with the same `name` belong together. `RadioGroup` is shorter for a plain list. */
export function Radio({ hint, children, className, ...rest }: OptionProps) {
  return (
    <Option
      hint={hint}
      className={className}
      control={(describedBy) => (
        <span className="relative inline-flex">
          <input type="radio" aria-describedby={describedBy} {...rest} className={cn(mark, 'rounded-full')} />
          <span
            aria-hidden="true"
            className="pointer-events-none absolute inset-0 m-auto hidden size-2.5 rounded-full bg-wp-primary-fg peer-checked:block"
          />
        </span>
      )}
    >
      {children}
    </Option>
  );
}

/** One of many pictures; those with the same `name` belong together. */
export function PictureRadio({ label, children, ...rest }: OptionProps & { label: string }) {
  return (
    <span
      title={label}
      className={cn(
        'relative inline-flex size-9 items-center justify-center rounded border border-wp-border bg-wp-surface [&>svg]:size-5',
        'has-checked:border-2 has-checked:border-wp-accent has-checked:bg-wp-selected has-disabled:opacity-50',
        'has-focus-visible:outline-2 has-focus-visible:outline-offset-2 has-focus-visible:outline-wp-accent',
      )}
    >
      {/* Over the whole picture: what is clicked is the control itself. */}
      <input
        type="radio"
        aria-label={label}
        {...rest}
        className="absolute inset-0 cursor-pointer appearance-none rounded outline-none disabled:cursor-not-allowed"
      />
      {children}
    </span>
  );
}

/** On or off, at once. */
export function Switch({ hint, children, className, ...rest }: OptionProps) {
  return (
    <Option
      hint={hint}
      className={className}
      control={(describedBy) => (
        <span className="relative inline-flex">
          <input
            type="checkbox"
            role="switch"
            aria-describedby={describedBy}
            {...rest}
            className={cn(mark, 'h-6.5 w-11 rounded-full')}
          />
          <span
            aria-hidden="true"
            className="pointer-events-none absolute start-1 top-1 size-4.5 rounded-full bg-wp-control transition-[inset-inline-start] peer-checked:start-5.5 peer-checked:bg-wp-primary-fg motion-reduce:transition-none"
          />
        </span>
      )}
    >
      {children}
    </Option>
  );
}

export interface ChoiceOption<T extends string> {
  value: T;
  label: ReactNode;
  icon?: ReactNode;
  hint?: ReactNode;
  disabled?: boolean;
}

export interface ChoiceProps<T extends string> {
  /** What is chosen: read out before the options, and shown by `RadioGroup`. */
  label: string;
  value: T | undefined;
  onChange: (value: T) => void;
  options: readonly ChoiceOption<T>[];
  className?: string;
  disabled?: boolean;
}

/** One of a few options that need words; for a long list `Select`. */
export function RadioGroup<T extends string>(props: ChoiceProps<T>) {
  const name = useId();
  return (
    <fieldset disabled={props.disabled} className={cn('flex flex-col text-sm', props.className)}>
      <legend className="mb-1 font-semibold">{props.label}</legend>
      {props.options.map((option) => (
        <Radio
          key={option.value}
          name={name}
          value={option.value}
          checked={option.value === props.value}
          disabled={option.disabled}
          hint={option.hint}
          onChange={() => props.onChange(option.value)}
        >
          {option.label}
        </Radio>
      ))}
    </fieldset>
  );
}

/** One of two to four short words that change what is shown, at once. */
export function Segmented<T extends string>(props: ChoiceProps<T> & { size?: 'md' | 'sm' }) {
  const name = useId();
  return (
    <div
      role="radiogroup"
      aria-label={props.label}
      className={cn(
        'inline-flex max-w-full gap-1 rounded-button border border-wp-control bg-wp-surface p-0.75 text-sm',
        props.className,
      )}
    >
      {props.options.map((option) => (
        <label
          key={option.value}
          className={cn(
            'relative flex min-w-0 flex-auto cursor-pointer items-center justify-center gap-2 rounded-button font-semibold [&>svg]:size-4',
            props.size === 'sm' ? 'min-h-6.5 px-2' : 'min-h-8.5 px-3.5',
            'has-checked:bg-wp-primary has-checked:text-wp-primary-fg has-disabled:cursor-not-allowed has-disabled:opacity-50',
            'has-focus-visible:outline-2 has-focus-visible:outline-offset-2 has-focus-visible:outline-wp-accent',
          )}
        >
          {/* Over the whole word: what is clicked is the control itself. */}
          <input
            type="radio"
            name={name}
            value={option.value}
            checked={option.value === props.value}
            disabled={props.disabled === true || option.disabled === true}
            onChange={() => props.onChange(option.value)}
            className="absolute inset-0 cursor-pointer appearance-none rounded-button outline-none"
          />
          {option.icon}
          <span className="truncate">{option.label}</span>
        </label>
      ))}
    </div>
  );
}
