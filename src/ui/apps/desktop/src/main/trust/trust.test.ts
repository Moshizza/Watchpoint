import { EventEmitter } from 'node:events';
import { describe, expect, it } from 'vitest';
import { fingerprintOf, formatFingerprint, verifyPinnedChain, type CertificateLike } from './certificates.ts';
import { caA, caAClone, caB, evil, intA, leafA, leafB, leafClone, leafDirect, leafOther } from './fixtures.ts';
import {
  refuseCertificateErrors,
  TrustManager,
  verifyResult,
  type TrustProfile,
  type VerifyRequest,
} from './TrustManager.ts';

const now = () => new Date('2027-06-01T00:00:00Z');
const pin = fingerprintOf(caA);
const pinned: TrustProfile = {
  id: 'p1',
  urls: ['https://wp1.site.local:8443', 'https://wp2.site.local'],
  trustMode: 'pinnedCa',
  caFingerprintSha256: pin,
};
const system: TrustProfile = { id: 'p2', urls: ['https://public.example'], trustMode: 'system' };

const chain = (...pems: string[]): CertificateLike => {
  const [first, ...rest] = pems;
  return { data: first ?? '', ...(rest.length > 0 ? { issuerCert: chain(...rest) } : {}) };
};
const request = (
  hostname: string,
  certificate: CertificateLike,
  chromium = 'net::ERR_CERT_AUTHORITY_INVALID',
): VerifyRequest => ({
  hostname,
  certificate,
  verificationResult: chromium,
  errorCode: chromium === 'net::OK' ? 0 : -202,
});
const manager = (active: TrustProfile | undefined = pinned, all: TrustProfile[] = [pinned, system]) =>
  new TrustManager({ activeProfile: () => active, profiles: () => all, now });

describe('TrustManager', () => {
  it('DSK-U-003 pinned CA accepts a matching chain (with or without the root sent)', () => {
    const trust = manager();
    expect(trust.verify(request('wp1.site.local', chain(leafA, intA, caA)))).toBe(verifyResult.accept);
    expect(trust.verify(request('wp2.site.local', chain(leafDirect, caA)))).toBe(verifyResult.accept);
    // The server sent no root: the CA stored at trust time completes the chain.
    const withStoredCa = manager({ ...pinned, caCertificatePem: caA });
    expect(withStoredCa.verify(request('wp1.site.local', chain(leafA, intA)))).toBe(verifyResult.accept);
    expect(manager().verify(request('wp1.site.local', chain(leafA, intA)))).toBe(verifyResult.reject);
  });

  it('DSK-U-003 pinned CA rejects another CA, a look-alike CA, wrong host, expiry and non-CA issuers', () => {
    const trust = manager({ ...pinned, caCertificatePem: caA });
    expect(trust.verify(request('wp1.site.local', chain(leafB, caB)))).toBe(verifyResult.reject);
    // Same CA name, different key: names are not enough.
    expect(trust.verify(request('wp1.site.local', chain(leafClone, caAClone)))).toBe(verifyResult.reject);
    // A forged chain claiming the pinned CA as issuer without its signature.
    expect(trust.verify(request('wp1.site.local', chain(leafClone, caA)))).toBe(verifyResult.reject);
    expect(trust.verify(request('wp1.site.local', chain(leafOther, caA)))).toBe(verifyResult.reject);
    expect(trust.verify(request('wp1.site.local', chain(evil, leafDirect, caA)))).toBe(verifyResult.reject);
    // Chromium's own "OK" does not bypass the pin (a publicly trusted certificate is still rejected).
    expect(trust.verify(request('wp1.site.local', chain(leafB, caB), 'net::OK'))).toBe(verifyResult.reject);
    const later = new TrustManager({
      activeProfile: () => pinned,
      profiles: () => [pinned],
      now: () => new Date('2040-01-01T00:00:00Z'),
    });
    expect(later.verify(request('wp1.site.local', chain(leafA, intA, caA)))).toBe(verifyResult.reject);
    // Pinned without a fingerprint never falls back to the system store.
    const broken = manager({ id: 'p3', urls: ['https://wp1.site.local'], trustMode: 'pinnedCa' });
    expect(broken.verify(request('wp1.site.local', chain(leafA, intA, caA), 'net::OK'))).toBe(verifyResult.reject);
  });

  it('DSK-U-003 the chain checks report why', () => {
    const at = now();
    expect(verifyPinnedChain({ chain: [leafB, caB], hostname: 'wp1.site.local', pin, now: at })).toMatchObject({
      ok: false,
      reason: 'pinNotInChain',
      presentedFingerprint: fingerprintOf(caB),
    });
    expect(verifyPinnedChain({ chain: [leafOther, caA], hostname: 'wp1.site.local', pin, now: at })).toMatchObject({
      reason: 'hostMismatch',
    });
    expect(
      verifyPinnedChain({ chain: [evil, leafDirect, caA], hostname: 'wp1.site.local', pin, now: at }),
    ).toMatchObject({ reason: 'issuerNotCa' });
    expect(verifyPinnedChain({ chain: [caA], hostname: 'wp1.site.local', pin, now: at })).toMatchObject({
      reason: 'leafIsCa',
    });
    expect(verifyPinnedChain({ chain: ['garbage'], hostname: 'wp1.site.local', pin, now: at })).toMatchObject({
      reason: 'parse',
    });
    expect(verifyPinnedChain({ chain: [leafClone, caA], hostname: 'wp1.site.local', pin, now: at })).toMatchObject({
      reason: 'badSignature',
    });
    expect(formatFingerprint('ABCD1234EF')).toBe('ABCD 1234 EF');
  });

  it("DSK-U-004 system mode and hosts of no profile pass Chromium's result through", () => {
    const trust = manager(system);
    expect(trust.verify(request('public.example', chain(leafB, caB), 'net::OK'))).toBe(verifyResult.useChromium);
    expect(trust.verify(request('public.example', chain(leafB, caB)))).toBe(verifyResult.useChromium);
    expect(trust.verify(request('unrelated.example', chain(leafB, caB)))).toBe(verifyResult.useChromium);
    // A pinned host stays pinned while another profile is active.
    expect(trust.verify(request('wp1.site.local', chain(leafB, caB), 'net::OK'))).toBe(verifyResult.reject);
  });

  it('DSK-U-004 install registers one verify proc that answers through the callback', () => {
    let proc: ((r: VerifyRequest, cb: (n: number) => void) => void) | null = null;
    manager().install({
      setCertificateVerifyProc: (p) => {
        proc = p;
      },
    });
    const results: number[] = [];
    expect(proc).not.toBeNull();
    (proc as unknown as (r: VerifyRequest, cb: (n: number) => void) => void)(
      request('wp1.site.local', chain(leafA, intA, caA)),
      (n) => results.push(n),
    );
    expect(results).toEqual([0]);
  });

  it('DSK-U-005 a changed fingerprint is reported as a mismatch and rejected', () => {
    const trust = manager();
    const mismatches: unknown[] = [];
    trust.onMismatch((m) => mismatches.push(m));
    expect(trust.verify(request('wp1.site.local', chain(leafB, caB)))).toBe(verifyResult.reject);
    expect(mismatches).toEqual([
      {
        profileId: 'p1',
        hostname: 'wp1.site.local',
        reason: 'pinNotInChain',
        expected: pin,
        presented: fingerprintOf(caB),
      },
    ]);
  });

  it('DSK-U-006 certificate-error is always rejected, never prevented', () => {
    const app = new EventEmitter();
    refuseCertificateErrors(app as never);
    let prevented = false;
    const answers: boolean[] = [];
    app.emit(
      'certificate-error',
      {
        preventDefault: () => {
          prevented = true;
        },
      },
      {},
      'https://wp1.site.local/?token=x',
      'net::ERR_CERT_DATE_INVALID',
      {},
      (trusted: boolean) => answers.push(trusted),
    );
    expect(answers).toEqual([false]);
    expect(prevented).toBe(false);
  });
});
