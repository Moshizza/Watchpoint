import { ApiError, NetworkError } from '@watchpoint/api-client';
import { useCulture, useT } from '@watchpoint/i18n';
import { useCallback } from 'react';

export interface ErrorText {
  /** Translated title (falls back to the code). */
  title: string;
  /** Translated messages of the field errors, with their JSON pointers. */
  fields: { path: string; message: string }[];
  traceId: string | undefined;
  code: string;
  args: Readonly<Record<string, unknown>>;
}

/** Translates API and network errors with `errors.<code>` and their arguments (spec UIC §8). */
export function useErrorText(): (error: unknown) => ErrorText {
  const t = useT('errors');
  const { culture } = useCulture();
  return useCallback(
    (error) => {
      const translate = (code: string, args: Readonly<Record<string, unknown>>): string => {
        // A time among the arguments is worded as a date of the reader's language.
        const from =
          code === 'licensing.restricted.history' && typeof args['from'] === 'string'
            ? new Intl.DateTimeFormat(culture, { dateStyle: 'medium', timeStyle: 'short' }).format(
                new Date(args['from']),
              )
            : args['from'];
        // Without an argument its text would show as it is written, with braces: a refusal of a whole document has no `reason`.
        const text = t(code, { reason: '', ...args, ...(from === undefined ? {} : { from }) });
        return text.startsWith('⟦') ? code : text;
      };
      if (error instanceof ApiError) {
        return {
          title: translate(error.code, error.args),
          fields: error.fieldErrors.map((f) => ({ path: f.path, message: translate(f.code, f.args) })),
          traceId: error.traceId,
          code: error.code,
          args: error.args,
        };
      }
      if (error instanceof NetworkError) {
        return {
          title: translate('common.network_error', {}),
          fields: [],
          traceId: undefined,
          code: 'common.network_error',
          args: {},
        };
      }
      return {
        title: translate('common.internal', {}),
        fields: [],
        traceId: undefined,
        code: 'common.internal',
        args: {},
      };
    },
    [t, culture],
  );
}
