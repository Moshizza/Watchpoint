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
  /** Transport (tests); defaults to the global `fetch`. */
  fetch?: (request: Request) => Promise<Response>;
  /** Operations (`METHOD /path/{template}`) that get an `Idempotency-Key`; defaults to the generated list. */
  idempotent?: ReadonlySet<string>;
  /** Key generator (tests); defaults to `crypto.randomUUID`. */
  newIdempotencyKey?: () => string;
}

export interface RequestInitLite {
  body?: unknown;
  /** Extra request headers, e.g. `If-Match` (spec API §5.4). */
  headers?: Record<string, string>;
  /** Skip the `Authorization` header and the refresh-on-401 logic (sign-in and refresh themselves). */
  anonymous?: boolean;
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
  /** Multipart upload with progress (XMLHttpRequest, since `fetch` has no upload progress). */
  upload(path: string, file: Blob, onProgress?: (progress: number) => void): Promise<unknown>;
}

const tokenExpired = 'identity.token.expired';

async function isTokenExpired(response: Response): Promise<boolean> {
  return (await apiErrorFromResponse(response.clone())).code === tokenExpired;
}

export function createApiClient(options: ApiClientOptions): ApiClient {
  const baseUrl = options.baseUrl.replace(/\/+$/, '');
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
      throw await apiErrorFromResponse(response);
    }
    return response;
  };

  const client = createClient<paths>({ baseUrl, fetch: run });
  client.use({
    onRequest({ request, schemaPath }) {
      const key = `${request.method.toUpperCase()} ${schemaPath}`;
      if (idempotent.has(key) && !request.headers.has('Idempotency-Key')) {
        request.headers.set('Idempotency-Key', newKey());
      }
      return request;
    },
  });

  const sendRaw = async <T>(method: string, path: string, init: RequestInitLite = {}): Promise<ApiAnswer<T>> => {
    const headers = new Headers({ Accept: 'application/json', ...init.headers });
    if (init.anonymous === true) {
      headers.set('X-Wp-Anonymous', '1');
    }
    const hasBody = init.body !== undefined;
    if (hasBody) {
      headers.set('Content-Type', 'application/json');
    }
    const response = await run(
      new Request(`${baseUrl}${path}`, {
        method,
        headers,
        ...(hasBody ? { body: JSON.stringify(init.body) } : {}),
      }),
    );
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
    signIn: (login, password) => requireAuth(holder).signIn(login, password),
    verifyMfa: (token, method, code) => requireAuth(holder).verifyMfa(token, method, code),
    changePassword: (token, password) => requireAuth(holder).changePassword(token, password),
    signOut: () => requireAuth(holder).signOut(),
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
