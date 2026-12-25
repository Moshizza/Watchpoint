import { ApiError } from '@watchpoint/api-client';
import { initI18n } from '@watchpoint/i18n';
import { renderHook } from '@testing-library/react';
import { beforeAll, expect, it } from 'vitest';
import { useErrorText } from './errors.ts';

beforeAll(() => initI18n({ culture: 'en' }));

it('UIC-U-070 an argument chooses the wording of an error, and one that is shown is isolated', () => {
  const { result } = renderHook(() => useErrorText());
  const title = (code: string, args: Record<string, unknown>) =>
    result.current(new ApiError({ status: 503, code, args })).title;
  expect(title('reports.pdf.unavailable', { reason: 'not_installed' })).toMatch(/^PDF is not installed/);
  expect(title('reports.pdf.unavailable', { reason: 'new_reason' })).toMatch(/does not start/);
  expect(title('reports.schedule.calendar_unknown', { calendar: 'night' })).toBe(
    'There is no calendar \u2068night\u2069.',
  );
});
