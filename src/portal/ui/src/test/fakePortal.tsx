import { QueryClientProvider } from '@tanstack/react-query';
import { render } from '@testing-library/react';
import { initI18n } from '@watchpoint/i18n';
import type { ReactNode } from 'react';
import { MemoryRouter } from 'react-router';
import { createApi, type Permission, type Schema, type Session, type WrongLine } from '../api.ts';
import { ApiContext } from '../shared/session.tsx';
import { createQueries } from '../shared/start.tsx';

export interface Call {
  /** `POST /api/v1/users`, with the query. */
  to: string;
  body: unknown;
  token: string | null;
}

export const refuse = (status: number, code?: string, lines?: readonly WrongLine[]) =>
  new Response(JSON.stringify({ code, lines }), {
    status,
    headers: { 'Content-Type': 'application/problem+json' },
  });
export const json = (value: unknown, status = 200) => Response.json(value, { status });
export const nothing = () => new Response(null, { status: 204 });

export const customer = (permissions: Permission[] = [], roles = ['customer.admin']): Schema['MeView'] => ({
  id: 'me',
  displayName: 'Amina',
  organisationId: 'org-1',
  roles,
  permissions,
});
export const colleague: Schema['UserView'] = {
  id: 'u-2',
  organisationId: 'org-1',
  displayName: 'Karim',
  email: 'karim@example.com',
  language: 'fr',
  roles: ['customer.user'],
  secondFactor: true,
  disabled: false,
};

/** A portal in memory: `answers` by method and path; the session is the test's to change. */
export function fakePortal(answers: Record<string, (body: unknown) => Response | Promise<Response>> = {}) {
  const portal = {
    calls: [] as Call[],
    session: { stage: 'none', csrfToken: 'token-1', staffSignIn: true, user: null } as Session,
    signIn(user: Schema['MeView']) {
      portal.session = { ...portal.session, stage: 'complete', csrfToken: 'token-2', user };
    },
    changes: () => portal.calls.filter((call) => !call.to.startsWith('GET ')),
  };
  const api = createApi(async (request) => {
    const { pathname, search } = new URL(request.url);
    const text = await request.text();
    const file = request.headers.get('Content-Type') !== 'application/json';
    const body: unknown = text === '' ? undefined : file ? text : JSON.parse(text);
    portal.calls.push({
      to: `${request.method} ${pathname}${search}`,
      body,
      token: request.headers.get('X-Csrf-Token'),
    });
    if (request.method !== 'GET' && request.headers.get('X-Csrf-Token') !== portal.session.csrfToken) {
      return refuse(400, 'portal.csrf');
    }
    const answer = answers[`${request.method} ${pathname}`];
    if (answer !== undefined) {
      return answer(body);
    }
    return request.method === 'GET' && pathname === '/api/v1/session'
      ? json(portal.session)
      : refuse(404, 'portal.not_found');
  });
  return { portal, api };
}

export async function show(
  page: ReactNode,
  { api }: Pick<ReturnType<typeof fakePortal>, 'api'>,
  { at = '/', culture = 'en' }: { at?: string; culture?: string } = {},
) {
  await initI18n({ culture });
  return render(
    <QueryClientProvider client={createQueries(api)}>
      <ApiContext value={api}>
        <MemoryRouter initialEntries={[at]}>{page}</MemoryRouter>
      </ApiContext>
    </QueryClientProvider>,
  );
}
