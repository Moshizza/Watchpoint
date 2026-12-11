import { createServer, type Server } from 'node:https';
import type { AddressInfo } from 'node:net';
import type { TLSSocket } from 'node:tls';
import { afterEach, describe, expect, it } from 'vitest';
import { generateWorkstationKey } from './csr.ts';
import { desktopSignIn, httpsPost, refuseClientCertificates, type MtlsPost, type SignInBody } from './DesktopSignIn.ts';
import { issue, testCa, testServer, type TestIssuer } from './testCertificates.ts';
import type { WorkstationEntry } from './Workstation.ts';

const body: SignInBody = {
  login: 'op',
  password: 'secret',
  clientKind: 'desktop',
  clientInstanceId: 'c1',
  workstationId: null,
};

function identity(ca: TestIssuer, id = 'WKS-7'): WorkstationEntry {
  const key = generateWorkstationKey('pc');
  return {
    workstationId: id,
    certificatePem: issue({ subject: id, publicKey: key.publicKey, issuer: ca }),
    key: key.privateKey,
    notAfter: '2030-01-01T00:00:00.000Z',
    enrolledAt: '2026-12-10T00:00:00.000Z',
  };
}

const servers: Server[] = [];
afterEach(async () => {
  await Promise.all(servers.splice(0).map((server) => new Promise((resolve) => server.close(resolve))));
});

/** An mTLS listener like the node's: client certificate required and checked against the site CA. */
async function mtlsNode(serverCa: TestIssuer, clientCa: TestIssuer) {
  const tlsMaterial = testServer(serverCa, ['localhost']);
  const seen: Array<{ path: string | undefined; subject: string | undefined; body: string }> = [];
  const server = createServer(
    {
      key: tlsMaterial.keyPem,
      cert: tlsMaterial.certificatePem,
      ca: [clientCa.certificatePem],
      requestCert: true,
      rejectUnauthorized: true,
    },
    (request, response) => {
      let text = '';
      request.on('data', (chunk: Buffer) => (text += chunk.toString()));
      request.on('end', () => {
        const peer = (request.socket as TLSSocket).getPeerCertificate();
        seen.push({ path: request.url, subject: String(peer.subject?.CN), body: text });
        response.writeHead(200, { 'content-type': 'application/json' });
        response.end(JSON.stringify({ accessToken: 'a', sessionId: 's' }));
      });
    },
  );
  servers.push(server);
  await new Promise<void>((resolve) => server.listen(0, 'localhost', resolve));
  return { port: (server.address() as AddressInfo).port, seen };
}

describe('workstation certificate sign-in', () => {
  it('DSK-U-032 presents the workstation certificate to the active profile node on its mTLS port', async () => {
    const ca = testCa();
    const node = await mtlsNode(ca, ca);
    const answer = await desktopSignIn(
      {
        origin: 'https://localhost:8443',
        port: node.port,
        profile: { trustMode: 'pinnedCa', caCertificatePem: ca.certificatePem },
        identity: identity(ca),
        body,
      },
      httpsPost,
    );
    expect(answer).toEqual({ status: 200, body: { accessToken: 'a', sessionId: 's' } });
    expect(node.seen).toHaveLength(1);
    expect(node.seen[0]?.path).toBe('/api/v1/auth/desktop/sign-in');
    expect(node.seen[0]?.subject).toBe('WKS-7');
    expect(JSON.parse(node.seen[0]?.body ?? '{}')).toMatchObject({
      login: 'op',
      clientKind: 'desktop',
      workstationId: 'WKS-7',
    });
  });

  it('DSK-U-032 a server outside the profile trust gets neither the request nor the password', async () => {
    const siteCa = testCa();
    const impostorCa = testCa('Impostor CA');
    const impostor = await mtlsNode(impostorCa, siteCa);
    const answer = await desktopSignIn(
      {
        origin: 'https://localhost:8443',
        port: impostor.port,
        profile: { trustMode: 'pinnedCa', caCertificatePem: siteCa.certificatePem },
        identity: identity(siteCa),
        body,
      },
      httpsPost,
    );
    expect(answer).toEqual({ status: 0 });
    expect(impostor.seen).toEqual([]);
  });

  it('DSK-U-032 nothing is sent without an https profile origin, a port, an enrolment or the pinned CA', async () => {
    const ca = testCa();
    const calls: string[] = [];
    const post: MtlsPost = (request) => {
      calls.push(request.url);
      return Promise.resolve({ status: 200, body: '{}' });
    };
    const base = {
      origin: 'https://wp1.site:8443',
      port: 8444,
      profile: { trustMode: 'system' as const },
      identity: identity(ca),
      body,
    };
    for (const input of [
      { ...base, origin: undefined },
      { ...base, origin: 'http://localhost:5080' },
      { ...base, port: undefined },
      { ...base, port: 70_000 },
      { ...base, identity: undefined },
      { ...base, profile: { trustMode: 'pinnedCa' as const } },
    ]) {
      expect(await desktopSignIn(input, post)).toEqual({ status: 0 });
    }
    expect(calls).toEqual([]);

    // The host is always the profile origin's: only the port comes from the node.
    expect(await desktopSignIn(base, post)).toEqual({ status: 200, body: {} });
    expect(await desktopSignIn({ ...base, origin: 'https://[::1]:8443' }, post)).toEqual({ status: 200, body: {} });
    expect(calls).toEqual([
      'https://wp1.site:8444/api/v1/auth/desktop/sign-in',
      'https://[::1]:8444/api/v1/auth/desktop/sign-in',
    ]);
  });

  it('DSK-U-032 a network failure answers status 0 (the UI signs in without the certificate)', async () => {
    const ca = testCa();
    const answer = await desktopSignIn(
      { origin: 'https://localhost:8443', port: 1, profile: { trustMode: 'system' }, identity: identity(ca), body },
      () => Promise.reject(new Error('ECONNREFUSED')),
    );
    expect(answer).toEqual({ status: 0 });
  });

  it('DSK-U-032 Chromium is never given a client certificate', () => {
    const handlers: Array<(...args: never[]) => void> = [];
    const logs: string[] = [];
    refuseClientCertificates({ on: (_event, listener) => handlers.push(listener as never) }, (m) => logs.push(m));
    let prevented = false;
    const given: unknown[][] = [];
    const handler = handlers[0] as unknown as (
      event: { preventDefault(): void },
      contents: unknown,
      url: string,
      list: unknown[],
      callback: (...args: unknown[]) => void,
    ) => void;
    handler(
      { preventDefault: () => (prevented = true) },
      {},
      'https://wp1.site:8443/api/v1/auth/sign-in?x=1',
      [{ subjectName: 'WKS-7' }, { subjectName: 'Personal' }],
      (...args) => given.push(args),
    );
    expect(prevented).toBe(true);
    expect(given).toEqual([[]]);
    expect(logs).toEqual(['client certificate requested by https://wp1.site:8443: none given']);
  });
});
