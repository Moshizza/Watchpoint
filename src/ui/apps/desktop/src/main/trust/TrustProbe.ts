import { z } from 'zod';
import { chainOf, fingerprintOf, formatFingerprint, verifyPinnedChain } from './certificates.ts';
import { verifyResult, type VerifyRequest } from './TrustManager.ts';

/** An isolated, in-memory session used only to inspect a new site (never the session the UI runs in). */
export interface ProbeSession {
  setCertificateVerifyProc(proc: (request: VerifyRequest, callback: (result: number) => void) => void): void;
  fetch(
    url: string,
    init?: { signal?: AbortSignal },
  ): Promise<{ ok: boolean; status: number; json(): Promise<unknown> }>;
}

export type ProbeErrorCode = 'unreachable' | 'notANode' | 'invalidCa' | 'caMismatch';

export class ProbeError extends Error {
  readonly code: ProbeErrorCode;
  constructor(code: ProbeErrorCode) {
    super(`site probe failed: ${code}`);
    this.code = code;
  }
}

export type ProbeResult =
  | { trust: 'system'; siteName: string | undefined }
  | {
      trust: 'prompt';
      siteName: string | undefined;
      caCertificatePem: string;
      fingerprint: string;
      /** In groups of 4 for comparison with `wpctl status` / the setup wizard. */
      formattedFingerprint: string;
    };

const infoSchema = z.object({ siteName: z.string().nullable().optional() }).loose();
const caSchema = z
  .object({ pem: z.string().optional(), certificate: z.string().optional() })
  .loose()
  .refine((value) => value.pem !== undefined || value.certificate !== undefined);

/**
 * Inspects a site before it becomes a profile (spec DSK §4.2 step 2, §4.3). Connects in an isolated
 * session that records the presented chain; a chain Chromium trusts gives a `system` profile, otherwise
 * `/system/ca` is fetched over that same untrusted connection and offered for out-of-band comparison.
 * The CA is offered only if the presented chain really ends in it; the fingerprint is computed here,
 * never taken from the server's answer.
 */
export async function probeSite(
  baseUrl: string,
  session: ProbeSession,
  options: { now?: () => Date; timeoutMs?: number } = {},
): Promise<ProbeResult> {
  const host = new URL(baseUrl).hostname.replace(/^\[|\]$/g, '');
  let presented: { chain: string[]; chromiumTrusted: boolean } | undefined;
  session.setCertificateVerifyProc((request, callback) => {
    if (request.hostname.replace(/^\[|\]$/g, '') !== host) {
      callback(verifyResult.reject);
      return;
    }
    presented ??= { chain: chainOf(request.certificate), chromiumTrusted: request.verificationResult === 'net::OK' };
    callback(verifyResult.accept);
  });

  const get = async (path: string): Promise<unknown> => {
    let response: Awaited<ReturnType<ProbeSession['fetch']>>;
    try {
      response = await session.fetch(new URL(path, baseUrl).toString(), {
        signal: AbortSignal.timeout(options.timeoutMs ?? 5_000),
      });
    } catch {
      throw new ProbeError('unreachable');
    }
    if (!response.ok) {
      throw new ProbeError('notANode');
    }
    try {
      return await response.json();
    } catch {
      throw new ProbeError('notANode');
    }
  };

  const info = infoSchema.safeParse(await get('/api/v1/system/info'));
  if (!info.success) {
    throw new ProbeError('notANode');
  }
  const siteName = info.data.siteName ?? undefined;
  // Plain HTTP (development) presents no certificate.
  if (presented === undefined || presented.chromiumTrusted) {
    return { trust: 'system', siteName };
  }

  const ca = caSchema.safeParse(await get('/api/v1/system/ca'));
  if (!ca.success) {
    throw new ProbeError('invalidCa');
  }
  const pem = ca.data.pem ?? ca.data.certificate ?? '';
  let fingerprint: string;
  try {
    fingerprint = fingerprintOf(pem);
  } catch {
    throw new ProbeError('invalidCa');
  }
  const check = verifyPinnedChain({
    chain: presented.chain,
    hostname: host,
    pin: fingerprint,
    pinnedCaPem: pem,
    now: options.now?.() ?? new Date(),
  });
  if (!check.ok) {
    throw new ProbeError('caMismatch');
  }
  return {
    trust: 'prompt',
    siteName,
    caCertificatePem: pem,
    fingerprint,
    formattedFingerprint: formatFingerprint(fingerprint),
  };
}
