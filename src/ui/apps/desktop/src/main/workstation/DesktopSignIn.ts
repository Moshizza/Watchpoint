import { createPrivateKey } from 'node:crypto';
import { request } from 'node:https';
import * as tls from 'node:tls';
import { z } from 'zod';
import type { WorkstationEntry } from './Workstation.ts';

export const desktopSignInPath = '/api/v1/auth/desktop/sign-in';

/** What the desktop UI may send: the ordinary sign-in body of a desktop client (IDN §13, DSK §11.1). */
export const signInBodySchema = z.strictObject({
  login: z.string().min(1).max(200),
  password: z.string().min(1).max(1_024),
  clientKind: z.literal('desktop'),
  clientInstanceId: z.string().min(1).max(100),
  workstationId: z.string().max(100).nullable().optional(),
  workstationName: z.string().max(100).optional(),
  side: z.enum(['operation', 'configuration']).optional(),
});
export type SignInBody = z.infer<typeof signInBodySchema>;

/** The node's answer, passed to the UI unchanged; `status: 0` means "not possible, sign in without it". */
export interface SignInAnswer {
  status: number;
  body?: unknown;
}

/** One mTLS POST (the real one is `httpsPost`; tests may swap it). */
export type MtlsPost = (request: {
  url: string;
  body: string;
  /** PKCS#8 PEM. */
  key: string;
  certificate: string;
  /** Pinned site CA (PEM), or undefined to use the system CAs. */
  ca: string | undefined;
  timeoutMs: number;
}) => Promise<{ status: number; body: string }>;

export interface DesktopSignInRequest {
  /** The node origin the sending window shows (the active profile's), `https://host:port`. */
  origin: string | undefined;
  /** `system/info.desktopSignInPort` of that node. */
  port: number | undefined;
  profile: { trustMode: 'pinnedCa' | 'system'; caCertificatePem?: string | undefined };
  identity: WorkstationEntry | undefined;
  body: SignInBody;
}

/**
 * The workstation certificate sign-in (spec DSK §11.1, DSK-U-032), made by the main process: the
 * certificate and key go only to the active profile's node, on its mTLS port, for this one endpoint, and
 * the server must pass the profile's trust (pinned CA or system CAs, host name checked). Without an
 * enrolment, a port or HTTPS, or when the node cannot be reached, it answers `status: 0` and the UI
 * signs in the ordinary way.
 */
export async function desktopSignIn(
  input: DesktopSignInRequest,
  post: MtlsPost,
  log?: (message: string) => void,
): Promise<SignInAnswer> {
  const { origin, port, identity } = input;
  if (origin === undefined || port === undefined || identity === undefined) {
    return { status: 0 };
  }
  const base = new URL(origin);
  if (base.protocol !== 'https:' || !Number.isInteger(port) || port < 1 || port > 65_535) {
    return { status: 0 };
  }
  // Same host as the profile origin: only the port comes from the node.
  const url = new URL(desktopSignInPath, base.origin);
  url.port = String(port);
  const pinned = input.profile.trustMode === 'pinnedCa';
  if (pinned && input.profile.caCertificatePem === undefined) {
    return { status: 0 }; // A pinned profile without its CA cannot check the mTLS listener.
  }
  try {
    const answer = await post({
      url: url.toString(),
      body: JSON.stringify({ ...input.body, workstationId: identity.workstationId }),
      key: createPrivateKey({ key: identity.key, format: 'der', type: 'pkcs8' })
        .export({ type: 'pkcs8', format: 'pem' })
        .toString(),
      certificate: identity.certificatePem,
      ca: pinned ? input.profile.caCertificatePem : undefined,
      timeoutMs: 15_000,
    });
    log?.(`workstation: certificate sign-in answered ${String(answer.status)}`);
    return { status: answer.status, body: parseJson(answer.body) };
  } catch (error) {
    log?.(`workstation: certificate sign-in failed (${error instanceof Error ? error.message : 'error'})`);
    return { status: 0 };
  }
}

function parseJson(text: string): unknown {
  try {
    return text === '' ? undefined : (JSON.parse(text) as unknown);
  } catch {
    return undefined;
  }
}

/** System CAs where Node offers them (Node ≥ 22.15), else Node's bundled roots. */
function systemCas(): string[] | undefined {
  const get = (tls as { getCACertificates?: (type: 'system' | 'bundled') => string[] }).getCACertificates;
  if (get === undefined) {
    return undefined;
  }
  return [...get('system'), ...get('bundled')];
}

/** The real mTLS POST over `node:https` (TLS 1.2+, the server checked before any byte of the body is sent). */
export const httpsPost: MtlsPost = (input) =>
  new Promise((resolve, reject) => {
    const ca = input.ca === undefined ? systemCas() : [input.ca];
    const outgoing = request(
      input.url,
      {
        method: 'POST',
        key: input.key,
        cert: input.certificate,
        ...(ca === undefined ? {} : { ca }),
        minVersion: 'TLSv1.2',
        rejectUnauthorized: true,
        agent: false,
        timeout: input.timeoutMs,
        headers: { 'content-type': 'application/json', accept: 'application/json' },
      },
      (response) => {
        const chunks: Buffer[] = [];
        let size = 0;
        response.on('data', (chunk: Buffer) => {
          size += chunk.length;
          if (size > 1_048_576) {
            outgoing.destroy(new Error('answer too large'));
            return;
          }
          chunks.push(chunk);
        });
        response.on('end', () =>
          resolve({ status: response.statusCode ?? 0, body: Buffer.concat(chunks).toString('utf8') }),
        );
        response.on('error', reject);
      },
    );
    outgoing.on('timeout', () => outgoing.destroy(new Error('timeout')));
    outgoing.on('error', reject);
    outgoing.end(input.body);
  });

/** The part of Electron's `app` used to answer client certificate requests. */
export interface ClientCertificateApp {
  on(
    event: 'select-client-certificate',
    listener: (
      event: { preventDefault(): void },
      webContents: unknown,
      url: string,
      list: unknown[],
      callback: (certificate?: unknown) => void,
    ) => void,
  ): unknown;
}

/**
 * Chromium never presents a client certificate (spec DSK §11.1): every request is answered with none, so no
 * OS certificate reaches a page, the node's or any other. The workstation certificate is used by
 * `desktopSignIn` only.
 */
export function refuseClientCertificates(app: ClientCertificateApp, log?: (message: string) => void): void {
  app.on('select-client-certificate', (event, _contents, url, _list, callback) => {
    event.preventDefault();
    callback();
    let origin = 'an unknown origin';
    try {
      origin = new URL(url).origin;
    } catch {
      // Keep the placeholder.
    }
    log?.(`client certificate requested by ${origin}: none given`);
  });
}
