import createClient, { type Client } from 'openapi-fetch';
import type { components, paths } from './generated/schema.d.ts';

export type Schema = components['schemas'];
export type Session = Schema['SessionView'];
export type Me = Schema['MeView'];
export type Permission = Schema['Permission'];

export interface WrongLine {
  /** 0 when it is about all of them. */
  line: number;
  what: string;
}

/** A refusal of the portal, with the code that the texts explain (spec LPT §15). */
export class PortalError extends Error {
  readonly status: number;
  readonly code: string;
  /** What is wrong in which line, when many came at once. */
  readonly lines: readonly WrongLine[];

  constructor(status: number, code: string, lines: readonly WrongLine[] = []) {
    super(code);
    this.name = 'PortalError';
    this.status = status;
    this.code = code;
    this.lines = lines;
  }
}

/** The code of an answer that has none of its own. */
function codeOf(status: number, problem: unknown): string {
  const code = typeof problem === 'object' && problem !== null ? (problem as { code?: unknown }).code : undefined;
  if (typeof code === 'string') {
    return code;
  }
  return status === 401
    ? 'page.signedOut'
    : status === 403
      ? 'portal.forbidden'
      : status === 429
        ? 'page.tooMany'
        : 'page.failed';
}

export interface Api {
  client: Client<paths>;
  /** Asks who is signed in, and takes the token that every change needs. */
  session(): Promise<Session>;
  /** Called when the portal says that nobody is signed in any more. */
  onSignedOut: (() => void) | undefined;
}

export function createApi(send: (request: Request) => Promise<Response> = (request) => globalThis.fetch(request)): Api {
  const client = createClient<paths>({ baseUrl: globalThis.location.origin, fetch: send });
  let token = '';
  const api: Api = {
    client,
    onSignedOut: undefined,
    async session() {
      const session = await result(client.GET('/api/v1/session'));
      token = session.csrfToken;
      return session;
    },
  };
  client.use({
    async onRequest({ request }) {
      if (request.method !== 'GET') {
        if (token === '') {
          await api.session(); // a page before the sign-in has not asked yet
        }
        request.headers.set('X-Csrf-Token', token);
      }
    },
    onResponse({ response, schemaPath }) {
      if (response.status === 401 && !schemaPath.startsWith('/api/v1/session')) {
        api.onSignedOut?.();
      }
    },
  });
  return api;
}

/** The answer of a call, or its refusal as an error. */
export async function result<T>(call: Promise<{ data?: T; error?: unknown; response: Response }>): Promise<T> {
  let answer: { data?: T; error?: unknown; response: Response };
  try {
    answer = await call;
  } catch {
    throw new PortalError(0, 'page.offline');
  }
  if (!answer.response.ok) {
    const { lines } = (answer.error ?? {}) as { lines?: WrongLine[] };
    throw new PortalError(answer.response.status, codeOf(answer.response.status, answer.error), lines);
  }
  return answer.data as T;
}
