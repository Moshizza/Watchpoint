import { describe, expect, it } from 'vitest';
import { fingerprintOf } from './certificates.ts';
import { caA, caB, intA, leafA, leafB } from './fixtures.ts';
import { ProbeError, probeSite, type ProbeSession } from './TrustProbe.ts';
import { TrustPrompts } from './TrustPrompts.ts';
import type { VerifyRequest } from './TrustManager.ts';

const now = () => new Date('2027-06-01T00:00:00Z');

/** A probe session that presents `chain` for every request and answers from `routes`. */
function fakeSession(chain: string[], chromium: string, routes: Record<string, unknown>) {
  let proc: ((r: VerifyRequest, cb: (n: number) => void) => void) | undefined;
  const decisions: number[] = [];
  const session: ProbeSession = {
    setCertificateVerifyProc: (p) => {
      proc = p;
    },
    fetch: (url) => {
      const { hostname, pathname } = new URL(url);
      const [first, ...rest] = chain;
      const certificate = rest.reduceRight<VerifyRequest['certificate'] | undefined>(
        (issuer, data) => ({ data, issuerCert: issuer }),
        undefined,
      );
      proc?.(
        {
          hostname,
          certificate: { data: first ?? '', issuerCert: certificate },
          verificationResult: chromium,
          errorCode: chromium === 'net::OK' ? 0 : -202,
        },
        (n) => decisions.push(n),
      );
      if (decisions.at(-1) !== 0) {
        return Promise.reject(new Error('net::ERR_CERT'));
      }
      const body = routes[pathname];
      return Promise.resolve({
        ok: body !== undefined,
        status: body === undefined ? 404 : 200,
        json: () => Promise.resolve(body),
      });
    },
  };
  return { session, decisions };
}

describe('first connection to a site', () => {
  it('DSK-U-005 an untrusted site offers its CA for comparison, fingerprint computed locally', async () => {
    const { session } = fakeSession([leafA, intA], 'net::ERR_CERT_AUTHORITY_INVALID', {
      '/api/v1/system/info': { siteName: 'Main campus' },
      '/api/v1/system/ca': { pem: caA, fingerprintSha256: '00'.repeat(32) },
    });
    const result = await probeSite('https://wp1.site.local:8443', session, { now });
    expect(result).toMatchObject({ trust: 'prompt', siteName: 'Main campus', fingerprint: fingerprintOf(caA) });
    expect(result.trust === 'prompt' && result.formattedFingerprint.split(' ')).toHaveLength(16);
  });

  it('DSK-U-005 a CA unrelated to the presented chain is never offered', async () => {
    const { session } = fakeSession([leafB, caB], 'net::ERR_CERT_AUTHORITY_INVALID', {
      '/api/v1/system/info': { siteName: 'x' },
      '/api/v1/system/ca': { pem: caA },
    });
    await expect(probeSite('https://wp1.site.local', session, { now })).rejects.toMatchObject({ code: 'caMismatch' });
  });

  it('DSK-U-004 a publicly trusted site becomes a system-trust profile without prompt', async () => {
    const { session } = fakeSession([leafB, caB], 'net::OK', { '/api/v1/system/info': { siteName: 'Public' } });
    expect(await probeSite('https://wp1.site.local', session, { now })).toEqual({
      trust: 'system',
      siteName: 'Public',
    });
  });

  it('DSK-U-005 the probe session refuses other hosts and reports unreachable / non-node sites', async () => {
    const { session, decisions } = fakeSession([leafA, intA], 'net::ERR', {});
    await expect(probeSite('https://wp1.site.local', session, { now })).rejects.toBeInstanceOf(ProbeError);
    expect(decisions).toEqual([0]);
    const other = fakeSession([leafA], 'net::ERR', {});
    other.session.fetch = () => Promise.reject(new Error('down'));
    await expect(probeSite('https://wp1.site.local', other.session, { now })).rejects.toMatchObject({
      code: 'unreachable',
    });
  });

  it('DSK-U-005 only an explicit, single-use acceptance yields a pinned profile; a changed fingerprint has no accept', () => {
    let clock = 0;
    let n = 0;
    const prompts = new TrustPrompts({ newId: () => `prompt-${++n}`, now: () => clock, ttlMs: 1000 });
    const model = prompts.open({
      url: 'https://wp1.site.local',
      siteName: 'Main',
      fingerprint: fingerprintOf(caA),
      formattedFingerprint: 'x',
      caCertificatePem: caA,
    });
    expect(prompts.accept('unknown', '')).toBeUndefined();
    expect(prompts.accept(model.promptId, '')).toMatchObject({
      name: 'Main',
      trustMode: 'pinnedCa',
      caFingerprintSha256: fingerprintOf(caA),
      urls: ['https://wp1.site.local'],
    });
    expect(prompts.accept(model.promptId, '')).toBeUndefined();

    const late = prompts.open({
      url: 'https://wp1.site.local',
      siteName: undefined,
      fingerprint: 'F',
      formattedFingerprint: 'F',
      caCertificatePem: caA,
    });
    clock = 5000;
    expect(prompts.accept(late.promptId, 'x')).toBeUndefined();

    const changed = TrustPrompts.changed({ name: 'Main' }, fingerprintOf(caA), fingerprintOf(caB));
    expect(changed.kind).toBe('changed');
    expect('promptId' in changed).toBe(false);
  });
});
