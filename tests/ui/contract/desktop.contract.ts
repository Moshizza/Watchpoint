import { expect, test } from '@playwright/test';
import { X509Certificate } from 'node:crypto';
import { readFile } from 'node:fs/promises';
import { request as httpsRequest } from 'node:https';
import { join } from 'node:path';
import type { DetailedPeerCertificate, TLSSocket } from 'node:tls';
import { fingerprintOf, type CertificateLike } from '../../../src/ui/apps/desktop/src/main/trust/certificates.ts';
import { caB } from '../../../src/ui/apps/desktop/src/main/trust/fixtures.ts';
import {
  TrustManager,
  verifyResult,
  type PinMismatch,
  type TrustProfile,
  type VerifyRequest,
} from '../../../src/ui/apps/desktop/src/main/trust/TrustManager.ts';
import { probeSite, type ProbeSession } from '../../../src/ui/apps/desktop/src/main/trust/TrustProbe.ts';
import { startNode, type RunningNode } from '../../e2e/harness/index.ts';

// Integration matrix §2.13, X-DSK-API-C-002 (kept with §2.12 because it runs the shell's TypeScript): the desktop
// shell's site probe and certificate pinning against a node serving HTTPS with its real site CA (SEC).

test.describe.configure({ mode: 'serial' });

const siteUrl = 'https://localhost:5443';

let node: RunningNode;

test.beforeAll(async () => {
  node = await startNode({ seed: 'm1-basic.json', settings: { Http: { Urls: [siteUrl] } } });
});

test.afterAll(async () => {
  try {
    expect(await node.unexpectedErrors(), 'node logged unexpected errors').toEqual([]);
  } finally {
    await node.dispose();
  }
});

/** The presented chain as Electron hands it to the verify proc: PEM certificates linked through `issuerCert`. */
function certificateOf(peer: DetailedPeerCertificate): CertificateLike {
  const seen = new Set<DetailedPeerCertificate>();
  const link = (cert: DetailedPeerCertificate): CertificateLike => {
    seen.add(cert);
    const issuer = cert.issuerCertificate as DetailedPeerCertificate | undefined;
    const next = issuer !== undefined && !seen.has(issuer) && issuer.raw !== undefined ? link(issuer) : undefined;
    return { data: new X509Certificate(cert.raw).toString(), ...(next ? { issuerCert: next } : {}) };
  };
  return link(peer);
}

/**
 * A Node `https` stand-in for an Electron session: it records nothing itself, hands every presented chain to the
 * installed verify proc (as Chromium does, with Chromium's own verdict in `errorCode`) and aborts when it rejects.
 */
class NodeSession implements ProbeSession {
  private proc: ((request: VerifyRequest, callback: (result: number) => void) => void) | null = null;

  setCertificateVerifyProc(proc: ((request: VerifyRequest, callback: (result: number) => void) => void) | null) {
    this.proc = proc;
  }

  fetch(url: string, init: { signal?: AbortSignal } = {}) {
    const target = new URL(url);
    return new Promise<{ ok: boolean; status: number; json(): Promise<unknown> }>((resolve, reject) => {
      const req = httpsRequest(
        target,
        { rejectUnauthorized: false, agent: false, ...(init.signal ? { signal: init.signal } : {}) },
        (response) => {
          const chunks: Buffer[] = [];
          response.on('data', (chunk: Buffer) => chunks.push(chunk));
          response.on('end', () => {
            const status = response.statusCode ?? 0;
            const body = Buffer.concat(chunks).toString('utf8');
            resolve({ ok: status >= 200 && status < 300, status, json: () => Promise.resolve(JSON.parse(body)) });
          });
        },
      );
      req.on('socket', (socket) => {
        (socket as TLSSocket).once('secureConnect', () => {
          const tls = socket as TLSSocket;
          const verify = this.proc;
          if (verify === null) {
            return;
          }
          verify(
            {
              hostname: target.hostname,
              certificate: certificateOf(tls.getPeerCertificate(true)),
              verificationResult: tls.authorized ? 'net::OK' : String(tls.authorizationError),
              errorCode: tls.authorized ? 0 : -202,
            },
            (result) => {
              if (result !== verifyResult.accept) {
                req.destroy(new Error(`certificate rejected (${result})`));
              }
            },
          );
        });
      });
      req.on('error', reject);
      req.end();
    });
  }
}

const profile = (pin: string, pem: string): TrustProfile => ({
  id: 'contract-site',
  urls: [siteUrl],
  trustMode: 'pinnedCa',
  caFingerprintSha256: pin,
  caCertificatePem: pem,
});

test('X-DSK-API-C-002 shell pinning with the real site CA accepts the node and rejects another CA', async () => {
  const siteCa = await readFile(join(node.dataDir, 'certs', 'site-ca.crt'), 'utf8');
  const siteFingerprint = fingerprintOf(siteCa);

  // Adding the site: the chain is not trusted by the system, so the CA is offered for out-of-band comparison, with the
  // fingerprint computed from the presented chain (DSK §4.2 step 2, §4.3).
  const probe = await probeSite(siteUrl, new NodeSession());
  expect(probe.trust).toBe('prompt');
  if (probe.trust !== 'prompt') {
    return;
  }
  expect(probe.fingerprint).toBe(siteFingerprint);
  expect(fingerprintOf(probe.caCertificatePem)).toBe(siteFingerprint);
  expect(probe.formattedFingerprint.replace(/ /g, '')).toBe(siteFingerprint);

  // Pinned to the site CA: the node's chain is accepted, and a request through the pinned session goes through.
  const pinned = new TrustManager({ activeProfile: () => profile(siteFingerprint, siteCa), profiles: () => [] });
  const accepted = new NodeSession();
  pinned.install(accepted);
  const info = await accepted.fetch(`${siteUrl}/api/v1/system/info`);
  expect(info.status).toBe(200);

  // Pinned to another CA: the same chain is rejected and reported as a mismatch.
  const other = fingerprintOf(caB);
  const mismatches: PinMismatch[] = [];
  const wrong = new TrustManager({ activeProfile: () => profile(other, caB), profiles: () => [] });
  wrong.onMismatch((mismatch) => mismatches.push(mismatch));
  const rejected = new NodeSession();
  wrong.install(rejected);
  await expect(rejected.fetch(`${siteUrl}/api/v1/system/info`)).rejects.toThrow(/certificate rejected/);
  expect(mismatches).toHaveLength(1);
  expect(mismatches[0]).toMatchObject({ profileId: 'contract-site', hostname: 'localhost', expected: other });
  expect(mismatches[0]?.presented).not.toBe(other);
});
