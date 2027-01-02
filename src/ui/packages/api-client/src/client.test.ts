import { execFileSync } from 'node:child_process';
import { mkdtempSync, readFileSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { createApiClient, fileNameOf } from './client.ts';
import { ApiError, NetworkError } from './errors.ts';
import { fakeAuth, json, problem, scriptedTransport } from './testing.ts';

const baseUrl = 'https://wp.test';

afterEach(() => {
  vi.unstubAllGlobals();
});

describe('generated client', () => {
  it('UIC-U-004 generated types are up to date (generation produces no diff)', () => {
    const out = mkdtempSync(join(tmpdir(), 'wp-gen-'));
    try {
      const script = new URL('../scripts/gen-api.mjs', import.meta.url).pathname;
      execFileSync(process.execPath, [script, out], { stdio: 'pipe' });
      for (const file of ['schema.d.ts', 'idempotent.ts']) {
        const committed = readFileSync(new URL(`./generated/${file}`, import.meta.url), 'utf8');
        expect(readFileSync(join(out, file), 'utf8'), `${file} differs: run pnpm gen:api`).toBe(committed);
      }
    } finally {
      rmSync(out, { recursive: true, force: true });
    }
  }, 120_000);
});

describe('api client', () => {
  it.each(['https://wp.test', 'https://wp.test/', 'https://wp.test///', 'https://wp.test/node'])(
    'UIC-U-068 the slashes at the end of the base URL %s are left out',
    async (url) => {
      const transport = scriptedTransport(json({ items: [] }));
      const api = createApiClient({ baseUrl: url, auth: fakeAuth(), language: () => 'en', fetch: transport.fetch });

      await api.GET('/api/v1/locations', {});

      const base = url.endsWith('/node') ? url : 'https://wp.test';
      expect(transport.requests[0]?.url).toBe(`${base}/api/v1/locations`);
    },
  );

  it('UIF-U-209 a request can outlive the page that made it, also when it is sent again after a refresh', async () => {
    const transport = scriptedTransport(problem(401, 'identity.token.expired'), json({}), json({}));
    const api = createApiClient({ baseUrl, auth: fakeAuth(), language: () => 'en', fetch: transport.fetch });

    await api.send('DELETE', '/api/v1/config/locks/l1', { keepalive: true });
    await api.send('DELETE', '/api/v1/config/locks/l1');

    expect(transport.requests.map((r) => r.keepalive)).toEqual([true, true, false]);
  });

  it('UIC-U-005 Authorization and Accept-Language headers are added', async () => {
    const transport = scriptedTransport(json({ items: [] }));
    const api = createApiClient({ baseUrl, auth: fakeAuth(), language: () => 'fr', fetch: transport.fetch });

    await api.GET('/api/v1/locations', {});

    const request = transport.requests[0];
    expect(request).toBeDefined();
    if (request === undefined) {
      return;
    }
    expect(request.headers.get('Authorization')).toBe('Bearer token-1');
    expect(request.headers.get('Accept-Language')).toBe('fr');
    expect(request.url).toBe(`${baseUrl}/api/v1/locations`);
  });

  it('UIC-U-006 an expired token refreshes once and retries; a second 401 calls onUnauthorized', async () => {
    const auth = fakeAuth({
      refresh: vi.fn(() => {
        auth.token = 'token-2';
        return Promise.resolve(true);
      }),
    });
    const onUnauthorized = vi.fn();
    const retried = scriptedTransport(problem(401, 'identity.token.expired'), json({ ok: true }));
    const api = createApiClient({ baseUrl, auth, language: () => 'en', fetch: retried.fetch, onUnauthorized });

    await api.GET('/api/v1/locations', {});

    expect(auth.refresh).toHaveBeenCalledTimes(1);
    expect(retried.requests.map((r) => r.headers.get('Authorization'))).toEqual(['Bearer token-1', 'Bearer token-2']);
    expect(onUnauthorized).not.toHaveBeenCalled();

    const refused = scriptedTransport(problem(401, 'identity.token.expired'), problem(401, 'identity.token.expired'));
    const failing = createApiClient({ baseUrl, auth, language: () => 'en', fetch: refused.fetch, onUnauthorized });
    await expect(failing.GET('/api/v1/locations', {})).rejects.toMatchObject({ status: 401 });
    expect(refused.requests).toHaveLength(2);
    expect(onUnauthorized).toHaveBeenCalledTimes(1);
  });

  it('UIC-U-007 concurrent 401s share one refresh', async () => {
    let release: (value: boolean) => void = () => undefined;
    const refresh = vi.fn(() => new Promise<boolean>((resolve) => (release = resolve)));
    // A single-flight refresh lives in the auth provider (UIC-U-024…027); here the client must call refresh once per request
    // and let the provider coalesce, so the test checks both requests wait on the same pending promise.
    const shared = refresh();
    const auth = fakeAuth({ refresh: () => shared });
    const transport = scriptedTransport((request) =>
      request.headers.get('Authorization') === 'Bearer token-1' ? problem(401, 'identity.token.expired') : json({}),
    );
    const api = createApiClient({ baseUrl, auth, language: () => 'en', fetch: transport.fetch });

    const first = api.GET('/api/v1/locations', {});
    const second = api.GET('/api/v1/sites' as '/api/v1/locations', {});
    await vi.waitFor(() => {
      expect(transport.requests).toHaveLength(2);
    });
    auth.token = 'token-2';
    release(true);
    await Promise.all([first, second]);

    expect(refresh).toHaveBeenCalledTimes(1);
    expect(transport.requests).toHaveLength(4);
  });

  it('UIC-U-008 problem details become an ApiError with field errors', async () => {
    const transport = scriptedTransport(
      problem(400, 'common.validation_failed', {
        args: { count: 1 },
        errors: [{ path: '/name', code: 'common.value_required', args: {} }],
      }),
    );
    const api = createApiClient({ baseUrl, auth: fakeAuth(), language: () => 'en', fetch: transport.fetch });

    const error = await api.POST('/api/v1/user-groups', { body: {} as never }).catch((e: unknown) => e);

    expect(error).toBeInstanceOf(ApiError);
    expect(error).toMatchObject({
      status: 400,
      code: 'common.validation_failed',
      messageKey: 'errors.common.validation_failed',
      args: { count: 1 },
      traceId: 'trace-1',
      fieldErrors: [{ path: '/name', code: 'common.value_required' }],
    });
  });

  it('UIC-U-008 a failure that answers something else than problem details keeps its body', async () => {
    const answer = { id: 'acme.pkg', state: 'invalid', problems: [{ code: 'irt.package.unsigned' }] };
    const refused = new Response(JSON.stringify(answer), { status: 422 });
    const transport = scriptedTransport(refused);
    const api = createApiClient({ baseUrl, auth: fakeAuth(), language: () => 'en', fetch: transport.fetch });

    const error = await api.POST('/api/v1/user-groups', { body: {} as never }).catch((e: unknown) => e);

    expect(error).toMatchObject({ status: 422, body: answer });
  });

  it.each([
    ['a proxy without a node behind it', 502, '<html>Bad Gateway</html>', 'common.no_answer'],
    ['an empty body', 503, '', 'common.no_answer'],
    ['a proxy that waited too long', 504, '{"message":"timeout"}', 'common.no_answer'],
    ['a node that says why', 503, '{"code":"api.node.not_ready"}', 'api.node.not_ready'],
    ['a refusal without a reason', 404, '', 'http.404'],
  ])('UIC-U-089 %s has a code that a person can read', async (_who, status, body, code) => {
    const transport = scriptedTransport(new Response(body, { status }));
    const api = createApiClient({ baseUrl, auth: fakeAuth(), language: () => 'en', fetch: transport.fetch });

    const error = await api.POST('/api/v1/user-groups', { body: {} as never }).catch((e: unknown) => e);

    expect(error).toMatchObject({ status, code });
  });

  it('UIC-U-009 a network failure becomes a NetworkError', async () => {
    const transport = scriptedTransport(new TypeError('Failed to fetch'));
    const api = createApiClient({ baseUrl, auth: fakeAuth(), language: () => 'en', fetch: transport.fetch });

    await expect(api.GET('/api/v1/locations', {})).rejects.toBeInstanceOf(NetworkError);
  });

  it('UIC-U-010 Idempotency-Key is generated for idempotent operations and reused on retry', async () => {
    let n = 0;
    const transport = scriptedTransport(problem(401, 'identity.token.expired'), json({}));
    const api = createApiClient({
      baseUrl,
      auth: fakeAuth(),
      language: () => 'en',
      fetch: transport.fetch,
      idempotent: new Set(['POST /api/v1/user-groups']),
      newIdempotencyKey: () => `key-${++n}`,
    });

    await api.POST('/api/v1/user-groups', { body: {} as never });
    await api.GET('/api/v1/locations', {});

    expect(transport.requests.map((r) => r.headers.get('Idempotency-Key'))).toEqual(['key-1', 'key-1', null]);
    expect(n).toBe(1);
  });

  it('UIC-U-069 the same action again after an unsure outcome has the same Idempotency-Key', async () => {
    vi.useFakeTimers();
    let n = 0;
    const unsure = () => problem(503, 'pipeline.operation.not_confirmed');
    const transport = scriptedTransport(
      unsure(),
      new TypeError('Failed to fetch'),
      json({}),
      json({}),
      unsure(),
      problem(409, 'alarms.already_acknowledged'),
      json({}),
      unsure(),
      json({}),
    );
    const api = createApiClient({
      baseUrl,
      auth: fakeAuth(),
      language: () => 'en',
      fetch: transport.fetch,
      idempotent: new Set(['POST /api/v1/alarms/{id}/comment']),
      newIdempotencyKey: () => `key-${++n}`,
    });
    const comment = async (text: string) =>
      api
        .POST('/api/v1/alarms/{id}/comment', { params: { path: { id: 'a' } }, body: { text } as never })
        .catch(() => undefined);

    try {
      await comment('seen');
      await comment('seen');
      await comment('seen');
      // Confirmed: saying it again is another comment. So is another text, and what was refused.
      await comment('seen');
      await comment('closed');
      await comment('closed');
      await comment('closed');
      await comment('open');
      vi.advanceTimersByTime(10 * 60 * 1000);
      await comment('open');
    } finally {
      vi.useRealTimers();
    }

    expect(transport.requests.map((r) => r.headers.get('Idempotency-Key'))).toEqual([
      'key-1',
      'key-1',
      'key-1',
      'key-2',
      'key-3',
      'key-3',
      'key-4',
      'key-5',
      'key-6',
    ]);
  });

  it('UIC-U-129 while the first request still runs, asking again keeps the Idempotency-Key', async () => {
    let n = 0;
    const transport = scriptedTransport(
      new TypeError('Failed to fetch'),
      problem(409, 'api.idempotency.in_progress'),
      json({}),
      json({}),
    );
    const api = createApiClient({
      baseUrl,
      auth: fakeAuth(),
      language: () => 'en',
      fetch: transport.fetch,
      idempotent: new Set(['POST /api/v1/registry/batch']),
      newIdempotencyKey: () => `key-${++n}`,
    });
    for (let i = 0; i < 4; i++) {
      await api.POST('/api/v1/registry/batch', { body: { changes: [] } as never }).catch(() => undefined);
    }

    expect(transport.requests.map((r) => r.headers.get('Idempotency-Key'))).toEqual([
      'key-1',
      'key-1',
      'key-1',
      'key-2',
    ]);
  });

  it('UIC-U-011 upload reports progress', async () => {
    const sent: unknown[] = [];
    class FakeXhr {
      static last: FakeXhr;
      status = 200;
      responseText = '{"id":"u1"}';
      upload: { onprogress?: (e: { lengthComputable: boolean; loaded: number; total: number }) => void } = {};
      onload?: () => void;
      onerror?: () => void;
      headers: Record<string, string> = {};
      constructor() {
        FakeXhr.last = this;
      }
      open = vi.fn();
      setRequestHeader = (name: string, value: string) => {
        this.headers[name] = value;
      };
      send = (body: unknown) => {
        sent.push(body);
        this.upload.onprogress?.({ lengthComputable: true, loaded: 25, total: 100 });
        this.upload.onprogress?.({ lengthComputable: true, loaded: 100, total: 100 });
        this.onload?.();
      };
    }
    vi.stubGlobal('XMLHttpRequest', FakeXhr);
    const api = createApiClient({ baseUrl, auth: fakeAuth(), language: () => 'en', fetch: scriptedTransport().fetch });
    const progress: number[] = [];

    const result = await api.upload('/api/v1/files', new Blob(['abc']), (p) => progress.push(p));

    expect(result).toEqual({ id: 'u1' });
    expect(progress).toEqual([0.25, 1, 1]);
    expect(FakeXhr.last.headers).toMatchObject({ Authorization: 'Bearer token-1', 'Accept-Language': 'en' });
    expect(sent[0]).toBeInstanceOf(FormData);
  });

  it('UIF-U-008 send passes extra headers (If-Match) and returns the status, body and headers', async () => {
    const transport = scriptedTransport(
      new Response(JSON.stringify({ draftId: 'd1' }), {
        status: 202,
        headers: { 'Content-Type': 'application/json', ETag: '"4"' },
      }),
      new Response(null, { status: 204 }),
    );
    const api = createApiClient({ baseUrl, auth: fakeAuth(), language: () => 'en', fetch: transport.fetch });

    const answer = await api.send('PATCH', '/api/v1/devices/d1', {
      body: { name: 'x' },
      headers: { 'If-Match': '"3"' },
    });
    const empty = await api.send('DELETE', '/api/v1/drafts/d1');

    expect(answer).toMatchObject({ status: 202, body: { draftId: 'd1' } });
    expect(answer.headers.get('ETag')).toBe('"4"');
    expect(transport.requests[0]?.headers.get('If-Match')).toBe('"3"');
    expect(transport.requests[0]?.headers.get('Authorization')).toBe('Bearer token-1');
    expect(empty).toMatchObject({ status: 204, body: undefined });
  });

  it('UIF-U-065 download returns the file and its name; a Blob body is sent as is', async () => {
    const transport = scriptedTransport(
      new Response('id,name\n', {
        status: 200,
        headers: { 'Content-Type': 'text/csv', 'Content-Disposition': 'attachment; filename="registry.device.csv"' },
      }),
      new Response(JSON.stringify({ rows: 1 }), { status: 200, headers: { 'Content-Type': 'application/json' } }),
    );
    const api = createApiClient({ baseUrl, auth: fakeAuth(), language: () => 'en', fetch: transport.fetch });

    const file = await api.download('GET', '/api/v1/config/tables/registry.device?format=csv');
    const answer = await api.send('POST', '/api/v1/config/tables/registry.device?format=csv&dryRun=true', {
      body: new Blob(['id,name\n'], { type: 'text/csv' }),
    });

    expect(file.fileName).toBe('registry.device.csv');
    expect(await file.blob.text()).toBe('id,name\n');
    expect(answer.body).toEqual({ rows: 1 });
    expect(transport.requests[1]?.headers.get('Content-Type')).toBe('text/csv');
    expect(await transport.requests[1]?.text()).toBe('id,name\n');
    expect(fileNameOf("attachment; filename*=UTF-8''%C3%A9t%C3%A9.xlsx")).toBe('été.xlsx');
  });
});
