import { ApiError } from '@watchpoint/api-client';
import { setReaderTimeZone } from '@watchpoint/i18n';
import { renderHook, waitFor } from '@testing-library/react';
import { afterEach, describe, expect, it } from 'vitest';
import { useErrorText } from '../shared/errors.ts';
import { renderOperation, tokens } from '../test-support/harness.tsx';

afterEach(() => setReaderTimeZone(undefined));

describe('the time zone of the reader', () => {
  it.each([
    ['of the profile', 'Asia/Tokyo', '7/2/26, 7:30 AM'],
    ['of the site when the profile names none', null, '7/1/26, 6:30 PM'],
  ])('UIO-U-190 a time in an error is shown in the time zone %s', async (_name, timeZone, shown) => {
    const signed = tokens();
    await renderOperation({
      signedIn: true,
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
