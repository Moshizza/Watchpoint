import { ApiError, NetworkError } from '@watchpoint/api-client';
import type { UseQueryResult } from '@tanstack/react-query';
import { describe, expect, it } from 'vitest';
import { keptQuery } from './keptQuery.ts';

const query = (data: string | undefined, error: unknown) =>
  ({ data, error, isPending: false }) as UseQueryResult<string, ApiError>;
const api = (status: number) => new ApiError({ status, code: `http.${status}` });

describe('kept query data', () => {
  it.each([api(500), api(502), api(503), api(504), api(408), new NetworkError('down')])(
    'UIO-U-097 data stays, outdated, after %o',
    (error) => {
      expect(keptQuery(query('old', error))).toMatchObject({ data: 'old', error: null, outdated: true });
      // Without data there is nothing to keep: the page shows the error.
      expect(keptQuery(query(undefined, error))).toMatchObject({ data: undefined, error, outdated: false });
    },
  );

  it.each([api(401), api(403), api(404), api(400), api(410)])('UIO-U-098 data goes after %o', (error) => {
    expect(keptQuery(query('old', error))).toMatchObject({ data: undefined, error, outdated: false });
  });

  it('UIO-U-097 a successful query is current', () => {
    expect(keptQuery(query('new', null))).toMatchObject({ data: 'new', error: null, outdated: false });
  });
});
