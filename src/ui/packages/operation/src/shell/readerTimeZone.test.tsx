import { ApiError } from '@watchpoint/api-client';
import { setReaderTimeZone } from '@watchpoint/i18n';
import { renderHook, waitFor } from '@testing-library/react';
import { afterEach, describe, expect, it } from 'vitest';
import { useErrorText } from '../shared/errors.ts';
import { renderOperation, tokens } from '../test-support/harness.tsx';

afterEach(() => setReaderTimeZone(undefined));

describe('the time zone of the reader', () => {
  const site = '7/1/26, 6:30 PM';
  const person = '7/2/26, 7:30 AM';
  it.each([
    ['of the site on the operation side', '/devices', undefined, site],
    ['of the site on a side that says nothing else', '/extra', undefined, site],
    ['of the person where the side shows its times in it', '/extra', 'person' as const, person],
  ])('UIO-U-190 a time in an error is shown in the time zone %s', async (_name, path, timesOf, shown) => {
    const signed = tokens();
    await renderOperation({
      signedIn: true,
      initialEntries: [path],
      extensions: [
        {
          id: 'extra',
          routes: [{ path: 'extra', element: null }],
          side: {
            id: 'extra',
            root: '/extra',
            home: '/extra',
            navigator: null,
            ...(timesOf === undefined ? {} : { timesOf }),
          },
        },
      ],
      routes: {
        'GET /api/v1/site': () => ({ defaultTimezone: 'America/New_York' }),
        'POST /api/v1/auth/sign-in': () => ({ ...signed, user: { ...signed.user, timeZone: 'Asia/Tokyo' } }),
      },
    });

    const { result } = renderHook(() => useErrorText());
    const error = new ApiError({
      status: 403,
      code: 'licensing.restricted.history',
      args: { from: '2026-07-01T22:30:00.000Z' },
    });
    await waitFor(() => expect(result.current(error).title.replace(/\s/g, ' ')).toContain(shown));
  });
});
