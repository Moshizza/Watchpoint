import createClient, { type Client } from 'openapi-fetch';
import { createAuthProvider, type AuthProvider, type ClientDescriptor, type PlatformTokenStore } from './auth.ts';
import { ApiError, NetworkError, apiErrorFromProblem, apiErrorFromResponse } from './errors.ts';
import { idempotentOperations } from './generated/idempotent.ts';
import type { paths } from './generated/schema.d.ts';

export interface ApiClientOptions {
  /** E.g. `https://wp.site.local:8443`. */
  baseUrl: string;
  auth: AuthProvider;
  /** Sent as `Accept-Language` for display names. */
  language: () => string;
  /** Called after a refresh failed or a retried request was refused again. */
  onUnauthorized?: () => void;
  /** Called with each refusal (403) before the caller gets it: some are about the whole client, not the request. */
  onForbidden?: (error: ApiError) => void;
  /** Transport (tests); defaults to the global `fetch`. */
  fetch?: (request: Request) => Promise<Response>;
  /** Operations (`METHOD /path/{template}`) that get an `Idempotency-Key`; defaults to the generated list. */
  idempotent?: ReadonlySet<string>;
  /** Key generator (tests); defaults to `crypto.randomUUID`. */
  newIdempotencyKey?: () => string;
}

export interface RequestInitLite {
  /** JSON body, or a `Blob` sent as is with its own type (CSV/XLSX uploads). */
  body?: unknown;
  /** Extra request headers, e.g. `If-Match` (spec API §5.4). */
  headers?: Record<string, string>;
  /** Skip the `Authorization` header and the refresh-on-401 logic (sign-in and refresh themselves). */
  anonymous?: boolean;
  /** Gives the request up; it then fails like one without an answer. */
  signal?: AbortSignal;
  /** The request goes on when the page is closed: for a last word, at most 64 KB. */
  keepalive?: boolean;
}

/** The answer of {@link ApiClient.send}: a 2xx status with its body and headers (failures throw `ApiError`). */
export interface ApiAnswer<T = unknown> {
  status: number;
  /** Parsed JSON body; undefined when empty (`204`). */
  body: T;
  headers: Headers;
}

export interface ApiClient {
  GET: Client<paths>['GET'];
  POST: Client<paths>['POST'];
  PUT: Client<paths>['PUT'];
  PATCH: Client<paths>['PATCH'];
  DELETE: Client<paths>['DELETE'];
  /** Untyped call for endpoints whose answer the OpenAPI document does not describe (auth). */
  request(method: string, path: string, init?: RequestInitLite): Promise<unknown>;
  /** Untyped call that also returns the status and headers (`200` vs `202`, `ETag`). */
  send<T = unknown>(method: string, path: string, init?: RequestInitLite): Promise<ApiAnswer<T>>;
  /** Call whose answer is a file (CSV, XLSX, JSON bundle): the bytes and the file name of `Content-Disposition`. */
  download(method: string, path: string, init?: RequestInitLite): Promise<DownloadedFile>;
  /** Multipart upload with progress (XMLHttpRequest, since `fetch` has no upload progress). */
  upload(path: string, file: Blob, onProgress?: (progress: number) => void): Promise<unknown>;
}

/** A file answered by {@link ApiClient.download}. */
export interface DownloadedFile {
  blob: Blob;
  /** File name from `Content-Disposition`, when the server gives one. */
  fileName: string | undefined;
}

/** The `filename` of a `Content-Disposition` header (RFC 6266, plain or `filename*=UTF-8''…`). */
export function fileNameOf(disposition: string | null): string | undefined {
  if (disposition === null) {
    return undefined;
  }
  const extended = /filename\*\s*=\s*UTF-8''([^;]+)/i.exec(disposition);
  if (extended?.[1] !== undefined) {
    return decodeURIComponent(extended[1].trim());
  }
  const plain = /filename\s*=\s*"?([^";]+)"?/i.exec(disposition);
  return plain?.[1]?.trim();
}

const tokenExpired = 'identity.token.expired';

/** The service does not know whether the request was carried out; with the same key it is not carried out twice (spec API §5.5). */
const unsure: ReadonlySet<string> = new Set(['pipeline.operation.not_confirmed', 'api.idempotency.in_progress']);
/** How long the service recognises a repeat (spec PIP §8.3). */
const repeatable = 10 * 60 * 1000;

async function isTokenExpired(response: Response): Promise<boolean> {
  return (await apiErrorFromResponse(response.clone())).code === tokenExpired;
}

/** What a request asks for: the same for the same action again. */
async function fingerprint(request: Request): Promise<string> {
  return `${request.method} ${request.url} ${await request.clone().text()}`;
}

/** `url` without the slashes at its end. */
function withoutTrailingSlashes(url: string): string {
  let end = url.length;
  while (url[end - 1] === '/') {
    end -= 1;
  }
  return url.slice(0, end);
}

export function createApiClient(options: ApiClientOptions): ApiClient {
  const baseUrl = withoutTrailingSlashes(options.baseUrl);
  const transport = options.fetch ?? ((request: Request) => fetch(request));
  const idempotent = options.idempotent ?? idempotentOperations;
  const newKey = options.newIdempotencyKey ?? (() => crypto.randomUUID());

  const send = async (request: Request): Promise<Response> => {
    try {
      return await transport(request);
    } catch (cause) {
      throw new NetworkError('network request failed', { cause });
    }
  };

  const withAuth = async (request: Request, anonymous: boolean): Promise<Request> => {
    if (!anonymous) {
      const token = await options.auth.getAccessToken();
      if (token !== undefined) {
        request.headers.set('Authorization', `Bearer ${token}`);
      }
    }
    return request;
  };

  // openapi-fetch hands every request to this function; it adds the token, retries once after a refresh and turns
  // problem details into ApiError, so callers never see a non-2xx response.
  const run = async (request: Request): Promise<Response> => {
    const anonymous = request.headers.get('X-Wp-Anonymous') === '1';
    request.headers.delete('X-Wp-Anonymous');
    request.headers.set('Accept-Language', options.language());
    const retry = request.clone();
    let response = await send(await withAuth(request, anonymous));
    if (!anonymous && response.status === 401 && (await isTokenExpired(response))) {
      if (await options.auth.refresh()) {
        response = await send(await withAuth(retry, false));
      }
      if (response.status === 401) {
        options.onUnauthorized?.();
      }
    }
    if (!response.ok) {
      const error = await apiErrorFromResponse(response);
      if (response.status === 403) {
        options.onForbidden?.(error);
      }
      throw error;
    }
    return response;
  };

  // The keys of requests without a sure outcome: the user who asks for the same again gets it once.
  const unconfirmed = new Map<string, { key: string; until: number }>();
  const runKeyed = async (request: Request): Promise<Response> => {
    const key = request.headers.get('Idempotency-Key');
    if (key === null) {
      return run(request);
    }
    const asked = await fingerprint(request);
    const until = Date.now() + repeatable;
    try {
      const response = await run(request);
      unconfirmed.delete(asked);
      return response;
    } catch (error) {
      const known = unconfirmed.get(asked);
      if (!(error instanceof NetworkError || (error instanceof ApiError && unsure.has(error.code)))) {
        unconfirmed.delete(asked);
      } else if (known?.key !== key) {
        unconfirmed.set(asked, { key, until });
      }
      throw error;
    }
  };

  const client = createClient<paths>({ baseUrl, fetch: runKeyed });
  client.use({
    async onRequest({ request, schemaPath }) {
      const operation = `${request.method.toUpperCase()} ${schemaPath}`;
      if (idempotent.has(operation) && !request.headers.has('Idempotency-Key')) {
        const known = unconfirmed.get(await fingerprint(request));
        request.headers.set('Idempotency-Key', known !== undefined && known.until > Date.now() ? known.key : newKey());
      }
      return request;
    },
  });

  const respond = async (method: string, path: string, init: RequestInitLite, accept: string): Promise<Response> => {
    const headers = new Headers({ Accept: accept, ...init.headers });
    if (init.anonymous === true) {
      headers.set('X-Wp-Anonymous', '1');
    }
    let body: BodyInit | undefined;
    if (init.body instanceof Blob) {
      headers.set('Content-Type', init.body.type === '' ? 'application/octet-stream' : init.body.type);
      body = init.body;
    } else if (init.body !== undefined) {
      headers.set('Content-Type', 'application/json');
      body = JSON.stringify(init.body);
    }
    return run(
      new Request(`${baseUrl}${path}`, {
        method,
        headers,
        ...(body === undefined ? {} : { body }),
        ...(init.signal === undefined ? {} : { signal: init.signal }),
        ...(init.keepalive === true ? { keepalive: true } : {}),
      }),
    );
  };

  const sendRaw = async <T>(method: string, path: string, init: RequestInitLite = {}): Promise<ApiAnswer<T>> => {
    const response = await respond(method, path, init, 'application/json');
    const text = await response.text();
    return {
      status: response.status,
      body: (text.length > 0 ? JSON.parse(text) : undefined) as T,
      headers: response.headers,
    };
  };

  return {
    GET: client.GET.bind(client),
    POST: client.POST.bind(client),
    PUT: client.PUT.bind(client),
    PATCH: client.PATCH.bind(client),
    DELETE: client.DELETE.bind(client),
    async request(method, path, init = {}) {
      return (await sendRaw(method, path, init)).body;
    },
    send: sendRaw,
    async download(method, path, init = {}) {
      const response = await respond(method, path, init, '*/*');
      return { blob: await response.blob(), fileName: fileNameOf(response.headers.get('Content-Disposition')) };
    },
    async upload(path, file, onProgress) {
      const send = async (token: string | undefined) =>
        new Promise<{ status: number; body: string }>((resolve, reject) => {
          const xhr = new XMLHttpRequest();
          xhr.open('POST', `${baseUrl}${path}`);
          if (token !== undefined) {
            xhr.setRequestHeader('Authorization', `Bearer ${token}`);
          }
          xhr.setRequestHeader('Accept-Language', options.language());
          xhr.upload.onprogress = (event) => {
            if (event.lengthComputable) {
              onProgress?.(event.loaded / event.total);
            }
          };
          xhr.onload = () => {
            resolve({ status: xhr.status, body: xhr.responseText });
          };
          xhr.onerror = () => {
            reject(new NetworkError('upload failed'));
          };
          const form = new FormData();
          form.append('file', file);
          xhr.send(form);
        });
      const result = await send(await options.auth.getAccessToken());
      if (result.status < 200 || result.status >= 300) {
        let problem: unknown;
        try {
          problem = JSON.parse(result.body);
        } catch {
          problem = undefined;
        }
        throw apiErrorFromProblem(result.status, problem);
      }
      onProgress?.(1);
      return result.body.length > 0 ? (JSON.parse(result.body) as unknown) : undefined;
    },
  };
}

export interface ApiWithAuthOptions extends Omit<ApiClientOptions, 'auth'> {
  store: PlatformTokenStore;
  client: ClientDescriptor;
}

/** Builds the API client and its authentication provider together (each needs the other). */
export function createApiWithAuth(options: ApiWithAuthOptions): { api: ApiClient; auth: AuthProvider } {
  const holder: { auth?: AuthProvider } = {};
  const lazyAuth: AuthProvider = {
    getAccessToken: () => holder.auth?.getAccessToken() ?? Promise.resolve(undefined),
    refresh: () => holder.auth?.refresh() ?? Promise.resolve(false),
    resume: () => holder.auth?.resume() ?? Promise.resolve(false),
    signIn: (login, password) => requireAuth(holder).signIn(login, password),
    verifyMfa: (token, method, code) => requireAuth(holder).verifyMfa(token, method, code),
    beginMfaEnrolment: (token) => requireAuth(holder).beginMfaEnrolment(token),
    completeMfaEnrolment: (token, code) => requireAuth(holder).completeMfaEnrolment(token, code),
    changePassword: (token, password) => requireAuth(holder).changePassword(token, password),
    unlock: (password, totp) => requireAuth(holder).unlock(password, totp),
    exchangeExternal: (code) => requireAuth(holder).exchangeExternal(code),
    signOut: (how) => requireAuth(holder).signOut(how),
    get session() {
      return holder.auth?.session;
    },
    subscribe: (listener) => requireAuth(holder).subscribe(listener),
  };
  const api = createApiClient({ ...options, auth: lazyAuth });
  holder.auth = createAuthProvider(api, options.store, options.client, {
    ...(options.onUnauthorized ? { onUnauthorized: options.onUnauthorized } : {}),
  });
  return { api, auth: holder.auth };
}

function requireAuth(holder: { auth?: AuthProvider }): AuthProvider {
  if (holder.auth === undefined) {
    throw new Error('authentication provider is not ready');
  }
  return holder.auth;
}

export { ApiError };
