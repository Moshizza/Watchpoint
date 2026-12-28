import type { ApiClient } from './client.ts';
import { ApiError, apiErrorFromProblem } from './errors.ts';

/** Where the app runs; decides how the refresh token is kept (spec UIC §6). */
export interface ClientDescriptor {
  kind: 'desktop' | 'web' | 'mobile';
  /** Generated once and persisted by the platform. */
  clientInstanceId: string;
  appVersion: string;
  workstationId?: string;
  /** What the workstation calls itself, sent with a sign-in; the server shows it as not verified (IDN §12). */
  workstationName?: string;
}

/** The signed-in user as returned by the API (opaque to the client except for the id). */
export interface SessionUser {
  readonly id: string;
  readonly [key: string]: unknown;
}

export interface SessionInfo {
  readonly sessionId: string;
  readonly user: SessionUser | undefined;
  readonly clientKind: ClientDescriptor['kind'];
  /** Expiry of the current access token (epoch milliseconds). */
  readonly accessExpiresAt: number;
  /** The session goes on from an earlier page or start of the application: nobody has just given a password here. */
  readonly restored: boolean;
  /** When the client locks its screen, as the node says with every new token (spec UIO §4.2). */
  readonly idleLock?: IdleLockPolicy;
}

/** The person's idle time. Without a password at this site (external provider) a locked screen offers the sign-out only. */
export interface IdleLockPolicy {
  readonly seconds: number;
  readonly password: boolean;
}

/** Outcome of a sign-in step: either a session or the next step the user must complete. */
export type SignInResult =
  | { readonly status: 'signed'; readonly session: SessionInfo }
  | { readonly status: 'mfa'; readonly mfaToken: string; readonly methods: readonly string[] }
  | { readonly status: 'changePassword'; readonly changeToken: string }
  | { readonly status: 'mfaEnrolment'; readonly enrolmentToken: string };

/** What an authenticator application needs, shown once at the enrolment (spec IDN §10). */
export interface TotpEnrolment {
  /** Base32, to type where no QR code can be read. */
  readonly secret: string;
  /** The `otpauth://` address in the QR code. */
  readonly otpAuthUri: string;
}

export interface AuthProvider {
  /** The access token; refreshes first when it expires within 60 s. */
  getAccessToken(): Promise<string | undefined>;
  refresh(): Promise<boolean>;
  signIn(login: string, password: string): Promise<SignInResult>;
  /** Completes a sign-in that answered `mfa`. */
  verifyMfa(mfaToken: string, method: string, code: string): Promise<SignInResult>;
  /** Begins the enrolment of a sign-in that answered `mfaEnrolment`: a new secret each time. */
  beginMfaEnrolment(enrolmentToken: string): Promise<TotpEnrolment>;
  /** Confirms it with a code of the application: signed in, and the recovery codes, which are given only here. */
  completeMfaEnrolment(
    enrolmentToken: string,
    code: string,
  ): Promise<{ result: SignInResult; recoveryCodes: readonly string[] }>;
  /** Completes a sign-in that answered `changePassword`. */
  changePassword(changeToken: string, newPassword: string): Promise<SignInResult>;
  /**
   * The person of the session is at its locked screen: `totp` when the code of the second factor is still missing. The session goes on
   * as it is; nothing but the screen is opened with it (spec IDN §10).
   */
  unlock(password: string, totp?: string): Promise<'unlocked' | 'totp'>;
  signOut(): Promise<void>;
  readonly session: SessionInfo | undefined;
  subscribe(listener: (session: SessionInfo | undefined) => void): () => void;
}

/**
 * Provided by the app: the desktop keeps the refresh token in the OS keychain. The web client never has it (spec WEB §4): the
 * browser keeps it in a cookie that no script can read, and `csrfToken` gives the value that goes with it.
 */
export interface PlatformTokenStore {
  /** Web only: the value of the readable cookie; `undefined` when there is no session to go on with. */
  csrfToken?(): string | undefined;
  loadRefreshToken(): Promise<string | undefined>;
  saveRefreshToken(token: string | undefined): Promise<void>;
}

export interface AuthProviderOptions {
  /** Called when a refresh failed and the session is gone. */
  onUnauthorized?: () => void;
  /** Clock in epoch milliseconds (tests). */
  now?: () => number;
  /**
   * Desktop with an enrolled workstation (spec DSK §11.1): sends the sign-in body with the workstation
   * certificate and returns the node's answer unchanged. `status: 0`, or a refused certificate
   * (`identity.signin.workstation_certificate_invalid`), falls back to the ordinary sign-in.
   */
  signInWithCertificate?: (body: Record<string, unknown>) => Promise<{ status: number; body?: unknown }>;
}

interface TokensBody {
  accessToken: string;
  accessExpiresAt: string;
  /** `null` for the web client: the node sets a cookie. */
  refreshToken: string | null;
  sessionId: string;
  user?: SessionUser | null;
  idleLock?: IdleLockPolicy | null;
}

interface OutcomeBody {
  next?: string;
  mfaToken?: string;
  methods?: string[];
  changeToken?: string;
  enrolmentToken?: string;
}

const refreshMarginMs = 60_000;
/** Another tab renewed the shared cookie at the same moment: the new one is there after its answer. */
const otherTabMs = 250;
const superseded = 'identity.refresh.superseded';

/** Creates the authentication provider: tokens live in memory only; single-flight refresh (spec UIC §6). */
export function createAuthProvider(
  api: Pick<ApiClient, 'request'>,
  store: PlatformTokenStore,
  client: ClientDescriptor,
  options: AuthProviderOptions = {},
): AuthProvider {
  const now = options.now ?? (() => Date.now());
  const listeners = new Set<(session: SessionInfo | undefined) => void>();
  let accessToken: string | undefined;
  let refreshToken: string | undefined;
  let session: SessionInfo | undefined;
  let refreshing: Promise<boolean> | undefined;
  let restored = false;

  const identity = () => ({
    clientKind: client.kind,
    clientInstanceId: client.clientInstanceId,
    workstationId: client.workstationId ?? null,
  });
  const named = () => (client.workstationName === undefined ? {} : { workstationName: client.workstationName });
  // The web client's refresh token is a cookie; desktop and mobile persist it through the platform store.
  const persists = client.kind !== 'web';

  const publish = (next: SessionInfo | undefined) => {
    session = next;
    for (const listener of [...listeners]) {
      listener(next);
    }
  };

  const clear = async () => {
    accessToken = undefined;
    refreshToken = undefined;
    if (persists) {
      await store.saveRefreshToken(undefined);
    }
    publish(undefined);
  };

  const accept = async (tokens: TokensBody, restoredNow = false): Promise<SessionInfo> => {
    accessToken = tokens.accessToken;
    refreshToken = tokens.refreshToken ?? undefined;
    if (persists) {
      await store.saveRefreshToken(refreshToken);
    }
    const idleLock = tokens.idleLock ?? session?.idleLock;
    const next: SessionInfo = {
      sessionId: tokens.sessionId,
      user: tokens.user ?? session?.user,
      clientKind: client.kind,
      accessExpiresAt: Date.parse(tokens.accessExpiresAt),
      restored: restoredNow,
      ...(idleLock === undefined ? {} : { idleLock }),
    };
    publish(next);
    return next;
  };

  const outcome = async (body: OutcomeBody): Promise<SignInResult> => {
    switch (body.next) {
      case 'mfa':
        return { status: 'mfa', mfaToken: body.mfaToken ?? '', methods: body.methods ?? [] };
      case 'changePassword':
        return { status: 'changePassword', changeToken: body.changeToken ?? '' };
      case 'mfaEnrolment':
        return { status: 'mfaEnrolment', enrolmentToken: body.enrolmentToken ?? '' };
      default:
        return { status: 'signed', session: await accept(body as unknown as TokensBody) };
    }
  };

  const requestRefresh = async (): Promise<TokensBody> => {
    if (persists) {
      return (await api.request('POST', '/api/v1/auth/refresh', {
        body: { refreshToken, ...identity() },
        anonymous: true,
      })) as TokensBody;
    }
    const send = async () =>
      (await api.request('POST', '/api/v1/auth/refresh', {
        body: identity(),
        headers: { 'X-Watchpoint-Csrf': store.csrfToken?.() ?? '' },
        anonymous: true,
      })) as TokensBody;
    try {
      return await send();
    } catch (error) {
      if (!(error instanceof ApiError) || error.code !== superseded) {
        throw error;
      }
      await new Promise((resolve) => setTimeout(resolve, otherTabMs));
      return send();
    }
  };

  const doRefresh = async (): Promise<boolean> => {
    if (!restored) {
      restored = true;
      if (persists && refreshToken === undefined) {
        refreshToken = await store.loadRefreshToken();
      }
    }
    if (persists ? refreshToken === undefined : store.csrfToken?.() === undefined) {
      return false;
    }
    try {
      await accept(await requestRefresh(), session?.restored ?? true);
      return true;
    } catch (error) {
      // 5xx: the node cannot check the session now (e.g. database down, spec IDN §6.2). The session is not over: the
      // access token still opens the operation side until it ends, and the refresh token works again afterwards.
      // The same when other tabs of the browser were first twice in a row: the session goes on with their cookie.
      if (error instanceof ApiError && (error.status >= 500 || error.code === superseded)) {
        return false;
      }
      await clear();
      options.onUnauthorized?.();
      return false;
    }
  };

  const refresh = (): Promise<boolean> => {
    refreshing ??= doRefresh().finally(() => {
      refreshing = undefined;
    });
    return refreshing;
  };

  return {
    async getAccessToken() {
      if (accessToken === undefined && !restored) {
        await refresh();
      } else if (
        accessToken !== undefined &&
        session !== undefined &&
        session.accessExpiresAt - now() < refreshMarginMs
      ) {
        await refresh();
      }
      return accessToken;
    },
    refresh,
    async signIn(login, password) {
      restored = true;
      if (options.signInWithCertificate !== undefined) {
        const answer = await options.signInWithCertificate({ login, password, ...identity(), ...named() });
        if (answer.status >= 200 && answer.status < 300) {
          return outcome(answer.body as OutcomeBody);
        }
        const refused = apiErrorFromProblem(answer.status, answer.body);
        if (answer.status !== 0 && refused.code !== 'identity.signin.workstation_certificate_invalid') {
          throw refused;
        }
      }
      return outcome(
        (await api.request('POST', '/api/v1/auth/sign-in', {
          body: { login, password, ...identity(), ...named() },
          anonymous: true,
        })) as OutcomeBody,
      );
    },
    async verifyMfa(mfaToken, method, code) {
      return outcome(
        (await api.request('POST', '/api/v1/auth/mfa/verify', {
          body: { mfaToken, method, code, assertion: null, ...identity() },
          anonymous: true,
        })) as OutcomeBody,
      );
    },
    async beginMfaEnrolment(enrolmentToken) {
      return (await api.request('POST', '/api/v1/auth/mfa/enrol/totp', {
        body: { enrolmentToken, code: null, clientKind: client.kind, clientInstanceId: client.clientInstanceId },
        anonymous: true,
      })) as TotpEnrolment;
    },
    async completeMfaEnrolment(enrolmentToken, code) {
      const { tokens, recoveryCodes } = (await api.request('POST', '/api/v1/auth/mfa/enrol/totp/confirm', {
        body: { enrolmentToken, code, clientKind: client.kind, clientInstanceId: client.clientInstanceId },
        anonymous: true,
      })) as { tokens: OutcomeBody; recoveryCodes: string[] };
      return { result: await outcome(tokens), recoveryCodes };
    },
    async changePassword(changeToken, newPassword) {
      return outcome(
        (await api.request('POST', '/api/v1/auth/change-password', {
          body: { changeToken, new: newPassword, current: null },
          anonymous: true,
        })) as OutcomeBody,
      );
    },
    async unlock(password, totp) {
      const answer = (await api.request('POST', '/api/v1/auth/unlock', { body: { password, totp: totp ?? null } })) as {
        unlocked: boolean;
      };
      return answer.unlocked ? 'unlocked' : 'totp';
    },
    async signOut() {
      try {
        if (accessToken !== undefined) {
          await api.request('POST', '/api/v1/auth/sign-out', {});
        }
      } finally {
        await clear();
      }
    },
    get session() {
      return session;
    },
    subscribe(listener) {
      listeners.add(listener);
      return () => {
        listeners.delete(listener);
      };
    },
  };
}
