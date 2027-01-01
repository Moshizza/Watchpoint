import { TextInput, type TextInputProps } from '@watchpoint/ui';
import { useState } from 'react';

/**
 * An input whose text is its own while somebody types: an empty or unfinished value is not stored, but stays to be
 * finished. Without the focus it shows what is stored.
 */
export function HeldInput<T>(
  props: Omit<TextInputProps, 'value' | 'onChange' | 'onBlur'> & {
    value: string;
    /** The value of a text; undefined for one that cannot be stored. */
    parse(text: string): T | undefined;
    onValue(value: T): void;
  },
) {
  const { value, parse, onValue, ...input } = props;
  const [text, setText] = useState<string | undefined>(undefined);
  return (
    <TextInput
      size="sm"
      {...input}
      value={text ?? value}
      onChange={(event) => {
        setText(event.target.value);
        const parsed = parse(event.target.value);
        if (parsed !== undefined) {
          onValue(parsed);
        }
      }}
      onBlur={() => {
        setText(undefined);
      }}
    />
  );
}

/** A whole number in a range. */
export const wholeNumber =
  (min = -Infinity, max = Infinity) =>
  (text: string): number | undefined => {
    const number = text.trim() === '' ? NaN : Number(text);
    return Number.isInteger(number) && number >= min && number <= max ? number : undefined;
  };
