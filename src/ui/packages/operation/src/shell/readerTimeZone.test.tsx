import { ApiError } from '@watchpoint/api-client';
import { setReaderTimeZone } from '@watchpoint/i18n';
import { renderHook, waitFor } from '@testing-library/react';
import { afterEach, describe, expect, it } from 'vitest';
import { useErrorText } from '../shared/errors.ts';
import { renderOperation, tokens } from '../test-support/harness.tsx';

afterEach(() => setReaderTimeZone(undefined));

describe('the time zone of the reader', () => {
  const site = '7/1/26, 6:30 PM (EDT)';
  const person = '7/2/26, 7:30 AM\u2069';
  it.each([
    ['of the site, which it names, on the operation side', '/devices', undefined, 'Asia/Tokyo', site],
    [
      'of the site without its name for a person of the same zone',
      '/devices',
      undefined,
      'America/New_York',
      '6:30 PM\u2069',
    ],
    ['of the site on a side that says nothing else', '/extra', undefined, 'Asia/Tokyo', site],
    ['of the person where the side shows its times in it', '/extra', 'person' as const, 'Asia/Tokyo', person],
  ])('UIO-U-210 a time in an error is shown in the time zone %s', async (_name, path, timesOf, timeZone, shown) => {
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
        'POST /api/v1/auth/sign-in': () => ({ ...signed, user: { ...signed.user, timeZone } }),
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
