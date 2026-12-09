import { X509Certificate } from 'node:crypto';
import { isIP } from 'node:net';

/** The part of Electron's `Certificate` the pinning check reads. */
export interface CertificateLike {
  /** PEM. */
  readonly data: string;
  readonly issuerCert?: CertificateLike | undefined;
}

/** Longest chain followed (guards against loops and absurd chains). */
const maxChainLength = 8;

/** SHA-256 fingerprint of a certificate as 64 uppercase hex digits. */
export function fingerprintOf(cert: X509Certificate | string): string {
  const x509 = typeof cert === 'string' ? new X509Certificate(cert) : cert;
  return x509.fingerprint256.replace(/:/g, '').toUpperCase();
}

/** `ABCD 1234 …`: the fingerprint in groups of 4 hex digits, as shown for out-of-band comparison (spec DSK §4.3). */
export function formatFingerprint(fingerprint: string): string {
  return (fingerprint.match(/.{1,4}/g) ?? []).join(' ');
}

/** The presented chain, leaf first, as Electron links it through `issuerCert`. */
export function chainOf(leaf: CertificateLike): string[] {
  const chain: string[] = [];
  for (
    let cert: CertificateLike | undefined = leaf;
    cert !== undefined && chain.length < maxChainLength;
    cert = cert.issuerCert
  ) {
    if (chain.includes(cert.data)) {
      break;
    }
    chain.push(cert.data);
  }
  return chain;
}

export type PinFailure =
  'parse' | 'leafIsCa' | 'hostMismatch' | 'expired' | 'badSignature' | 'issuerNotCa' | 'pinNotInChain';

export type PinResult =
  | { ok: true }
  | {
      ok: false;
      reason: PinFailure;
      /** Fingerprint of the top of the presented chain (for the "fingerprint changed" page and the log). */
      presentedFingerprint?: string;
    };

const validAt = (cert: X509Certificate, now: Date) =>
  new Date(cert.validFrom).getTime() <= now.getTime() && now.getTime() <= new Date(cert.validTo).getTime();

const issuedBy = (cert: X509Certificate, issuer: X509Certificate) =>
  cert.checkIssued(issuer) && cert.verify(issuer.publicKey);

/**
 * Verifies a presented chain against a pinned CA (spec DSK §4.3, `trustMode = pinnedCa`): the leaf is a
 * non-CA certificate valid for `hostname` and `now`, every link is signed by the next certificate, every
 * issuer is a CA valid at `now`, and the chain reaches the CA whose SHA-256 fingerprint is `pin`.
 * `pinnedCaPem` (the CA stored at trust time) completes a chain whose server did not send its root.
 * Nothing else is trusted: the OS trust store is not consulted.
 */
export function verifyPinnedChain(options: {
  chain: readonly string[];
  hostname: string;
  pin: string;
  pinnedCaPem?: string | undefined;
  now: Date;
}): PinResult {
  let certs: X509Certificate[];
  let pinnedCa: X509Certificate | undefined;
  try {
    certs = options.chain.map((pem) => new X509Certificate(pem));
    pinnedCa = options.pinnedCaPem === undefined ? undefined : new X509Certificate(options.pinnedCaPem);
  } catch {
    return { ok: false, reason: 'parse' };
  }
  const leaf = certs[0];
  if (leaf === undefined) {
    return { ok: false, reason: 'parse' };
  }
  const top = certs[certs.length - 1] ?? leaf;
  const failure = (reason: PinFailure): PinResult => ({ ok: false, reason, presentedFingerprint: fingerprintOf(top) });

  if (leaf.ca) {
    return failure('leafIsCa');
  }
  const hostOk =
    isIP(options.hostname.replace(/^\[|\]$/g, '')) !== 0
      ? leaf.checkIP(options.hostname.replace(/^\[|\]$/g, '')) !== undefined
      : leaf.checkHost(options.hostname, { subject: 'never', wildcards: true, partialWildcards: false }) !== undefined;
  if (!hostOk) {
    return failure('hostMismatch');
  }
  if (!validAt(leaf, options.now)) {
    return failure('expired');
  }
  // The stored pinned CA may complete the chain, but only if its fingerprint is the pin.
  const pinnedMatches = pinnedCa !== undefined && fingerprintOf(pinnedCa) === options.pin;
  const candidates = pinnedMatches && pinnedCa !== undefined ? [...certs, pinnedCa] : certs;

  for (let index = 0; index + 1 < candidates.length; index++) {
    const cert = candidates[index] as X509Certificate;
    const issuer = candidates[index + 1] as X509Certificate;
    if (!issuer.ca) {
      return failure('issuerNotCa');
    }
    if (!issuedBy(cert, issuer)) {
      // A server that sent its root makes the stored CA redundant, not a broken link.
      if (index + 1 === candidates.length - 1 && candidates.length > certs.length) {
        break;
      }
      return failure('badSignature');
    }
    if (!validAt(issuer, options.now)) {
      return failure('expired');
    }
    if (fingerprintOf(issuer) === options.pin) {
      return { ok: true };
    }
  }
  return failure('pinNotInChain');
}
