import { useCulture } from '@watchpoint/i18n';
import { pick, type Text } from '@watchpoint/operation/synoptics';
import { fieldClass } from '../registry/fields.tsx';

/** The languages a text of a plan has (`schemas/synoptic.schema.json`). */
const languages = ['en', 'fr', 'ar'] as const;
export type Language = (typeof languages)[number];

/** A text as it is stored: without what is empty. */
export const written = (text: Text): Text =>
  Object.fromEntries(Object.entries(text).flatMap(([language, of]) => (of?.trim() ? [[language, of.trim()]] : [])));
export const isWritten = (text: Text) => pick(written(text), 'en') !== '';

/** One text in every language of a plan, the language of the page first. */
export function LanguageFields(props: {
  value: Text;
  label(language: Language): string;
  /** With more than one line. */
  long?: boolean;
  onChange(value: Text): void;
  /** One of the fields was left. */
  onLeave?(): void;
}) {
  const { culture } = useCulture();
  const own = culture.split('-')[0];
  const ordered = [...languages].sort((a, b) => Number(b === own) - Number(a === own));
  return ordered.map((language) => {
    const field = {
      className: fieldClass,
      lang: language,
      dir: 'auto',
      maxLength: 2_000,
      value: props.value[language] ?? '',
      onChange: (event: { target: { value: string } }) => {
        props.onChange({ ...props.value, [language]: event.target.value });
      },
      onBlur: () => props.onLeave?.(),
    };
    return (
      <label key={language} className="flex flex-col gap-1">
        {props.label(language)}
        {props.long === true ? <textarea rows={2} {...field} /> : <input {...field} />}
      </label>
    );
  });
}
