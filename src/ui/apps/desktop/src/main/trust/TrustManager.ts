import type { SiteProfile } from '../profiles/profile.ts';
import { chainOf, verifyPinnedChain, type CertificateLike, type PinFailure } from './certificates.ts';

/** Values of the `setCertificateVerifyProc` callback (Chromium net error codes). */
export const verifyResult = { accept: 0, reject: -2, useChromium: -3 } as const;

/** The part of Electron's certificate verify request the shell reads. */
export interface VerifyRequest {
  hostname: string;
  certificate: CertificateLike;
  verificationResult: string;
  errorCode: number;
}

export interface SessionLike {
  setCertificateVerifyProc(proc: ((request: VerifyRequest, callback: (result: number) => void) => void) | null): void;
}

export interface PinMismatch {
  profileId: string;
  hostname: string;
  reason: PinFailure;
  expected: string;
  presented: string | undefined;
}

/** A profile as the trust check reads it: the pin and the CA stored when it was accepted. */
export type TrustProfile = Pick<SiteProfile, 'id' | 'urls' | 'trustMode' | 'caFingerprintSha256'> & {
  caCertificatePem?: string | undefined;
};

export interface TrustManagerOptions {
  /** The profile whose node is loaded (its hosts are checked first). */
  activeProfile(): TrustProfile | undefined;
  /** All known profiles: a pinned host stays pinned even when its profile is not the active one. */
  profiles(): readonly TrustProfile[];
  now?: () => Date;
  log?: (message: string) => void;
}

const hostsOf = (profile: TrustProfile) => profile.urls.map((url) => new URL(url).hostname.replace(/^\[|\]$/g, ''));

/**
 * Certificate pinning per site profile (spec DSK §4.3). Installed once on the default session; decides
 * per hostname: pinned hosts accept only chains ending in their pinned CA, system hosts and hosts of no
 * profile keep Chromium's own result.
 */
export class TrustManager {
  private readonly options: TrustManagerOptions;
  private readonly mismatchListeners = new Set<(mismatch: PinMismatch) => void>();

  constructor(options: TrustManagerOptions) {
    this.options = options;
  }

  install(session: SessionLike): void {
    session.setCertificateVerifyProc((request, callback) => {
      callback(this.verify(request));
    });
  }

  /** Called when a pinned host presents a chain without its pinned CA (fingerprint changed or attack). */
  onMismatch(listener: (mismatch: PinMismatch) => void): () => void {
    this.mismatchListeners.add(listener);
    return () => {
      this.mismatchListeners.delete(listener);
    };
  }

  verify(request: VerifyRequest): number {
    const hostname = request.hostname.replace(/^\[|\]$/g, '');
    const profile = this.profileFor(hostname);
    if (profile === undefined || profile.trustMode === 'system') {
      return verifyResult.useChromium;
    }
    const pin = profile.caFingerprintSha256;
    if (pin === undefined) {
      // A pinned profile without a pin is invalid: never fall back to the system store.
      this.options.log?.(`trust: profile ${profile.id} is pinned without a fingerprint; rejecting ${hostname}`);
      return verifyResult.reject;
    }
    const result = verifyPinnedChain({
      chain: chainOf(request.certificate),
      hostname,
      pin,
      pinnedCaPem: profile.caCertificatePem,
      now: this.options.now?.() ?? new Date(),
    });
    if (result.ok) {
      return verifyResult.accept;
    }
    this.options.log?.(
      `trust: rejected ${hostname} for profile ${profile.id}: ${result.reason} (pinned ${pin}, presented ${result.presentedFingerprint ?? 'none'})`,
    );
    for (const listener of [...this.mismatchListeners]) {
      listener({
        profileId: profile.id,
        hostname,
        reason: result.reason,
        expected: pin,
        presented: result.presentedFingerprint,
      });
    }
    return verifyResult.reject;
  }

  private profileFor(hostname: string): TrustProfile | undefined {
    const active = this.options.activeProfile();
    if (active !== undefined && hostsOf(active).includes(hostname)) {
      return active;
    }
    const matches = this.options.profiles().filter((profile) => hostsOf(profile).includes(hostname));
    // The strictest wins when several profiles share a host.
    return matches.find((profile) => profile.trustMode === 'pinnedCa') ?? matches[0];
  }
}

/** The part of Electron's `app` used to refuse certificate errors. */
export interface CertificateErrorSource {
  on(
    event: 'certificate-error',
    listener: (
      event: { preventDefault(): void },
      webContents: unknown,
      url: string,
      error: string,
      certificate: unknown,
      callback: (trusted: boolean) => void,
    ) => void,
  ): unknown;
}

/** Certificate errors are never ignored (spec DSK §4.3, DSK-U-006): the handler always answers "not trusted". */
export function refuseCertificateErrors(app: CertificateErrorSource, log?: (message: string) => void): void {
  app.on('certificate-error', (_event, _webContents, url, error, _certificate, callback) => {
    log?.(`trust: certificate error ${error} for ${safeOrigin(url)} refused`);
    callback(false);
  });
}

function safeOrigin(url: string): string {
  try {
    return new URL(url).origin;
  } catch {
    return 'invalid url';
  }
}
