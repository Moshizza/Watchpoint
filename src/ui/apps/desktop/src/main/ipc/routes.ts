import { z } from 'zod';
import { channels, type DesktopInfo, type IdleState } from '../../shared/bridge.ts';
import { signInBodySchema, type SignInBody } from '../workstation/DesktopSignIn.ts';
import { route, schemas, type Route } from './Bridge.ts';

/** What the bridge routes need from the rest of the shell (wired in main.ts). */
export interface BridgeServices {
  info(profileId: string): DesktopInfo;
  vault: {
    load(profileId: string, userKey: string): string | undefined;
    save(profileId: string, userKey: string, token: string | undefined): void;
  };
  failover(senderProfileId: string): Promise<void>;
  openExternal(url: string): Promise<boolean>;
  /** Spec DSK §9; `senderId` is the calling window's `webContents` id. */
  windows: {
    open(route: string, options: { kind?: 'panel' | 'workspace' | undefined; monitor?: number | undefined }): void;
    restore(userKey: string): void;
    bringToFront(senderId: number): void;
    notify(title: string, body: string, route: string | undefined): void;
    isSoundLeader(senderId: number): boolean;
  };
  /** Spec DSK §9: one idle lock for the windows of a person. */
  idle: {
    load(profileId: string, userKey: string): IdleState | undefined;
    input(profileId: string, userKey: string, at: number): void;
    lock(profileId: string, userKey: string, last: number): IdleState;
    open(profileId: string, userKey: string, at: number): void;
  };
  local: {
    profiles(): unknown;
    probe(url: string): Promise<unknown>;
    connect(profileId: string): Promise<void>;
    remove(profileId: string): void;
    trustModel(): unknown;
    acceptTrust(promptId: string, name: string): Promise<unknown>;
    rejectTrust(promptId: string): void;
    offlineState(): unknown;
    retryNow(): Promise<void>;
    about(): unknown;
    discover(): Promise<unknown>;
    workstation(): unknown;
    enrollWorkstation(code: string): Promise<unknown>;
  };
  /** Workstation identity (spec DSK §11.1); `origin` is the sending window's node origin. */
  workstation: {
    status(profileId: string): unknown;
    enroll(profileId: string, origin: string, code: string): Promise<unknown>;
    signIn(profileId: string, origin: string, body: SignInBody): Promise<unknown>;
  };
  /** Kiosk exit prompt (spec DSK §12); answers the prompt window only, `senderId` is its `webContents` id. */
  kiosk: {
    exit(senderId: number, login: string, password: string): Promise<unknown>;
    cancel(senderId: number): void;
  };
}

/**
 * The channels and who may call them (spec DSK §7). The node UI gets the part 1 bridge; profile and
 * trust management are reachable from the shell's pages only, so a compromised node page can neither
 * read another profile's token nor accept a certificate. The profile id is always the sender window's,
 * never an argument.
 */
export function createBridgeRoutes(
  services: BridgeServices,
): Partial<Record<(typeof channels)[keyof typeof channels], Route>> {
  const routes = {
    [channels.getInfo]: route('remote', z.tuple([]), (context) => services.info(context.profileId ?? '')),
    [channels.tokensLoad]: route('remote', z.tuple([schemas.userKey]), (context, userKey) =>
      services.vault.load(context.profileId ?? '', userKey),
    ),
    [channels.tokensSave]: route(
      'remote',
      z.tuple([schemas.userKey, schemas.token.optional()]),
      (context, userKey, token) => {
        services.vault.save(context.profileId ?? '', userKey, token);
      },
    ),
    [channels.failover]: route('remote', z.tuple([]), (context) => services.failover(context.profileId ?? '')),
    [channels.openExternal]: route('remote', z.tuple([schemas.url]), async (_context, url) => {
      await services.openExternal(url);
    }),
    [channels.windowsOpen]: route(
      'remote',
      z.tuple([schemas.route, schemas.windowOptions]),
      (_context, path, options) => {
        services.windows.open(path, options ?? {});
      },
    ),
    [channels.windowsRestore]: route('remote', z.tuple([schemas.userKey]), (_context, userKey) => {
      services.windows.restore(userKey);
    }),
    [channels.windowsFront]: route('remote', z.tuple([]), (context) => {
      services.windows.bringToFront(context.senderId);
    }),
    [channels.notify]: route(
      'remote',
      z.tuple([schemas.title, schemas.body, schemas.route.optional()]),
      (_context, title, body, path) => {
        services.windows.notify(title, body, path);
      },
    ),
    [channels.soundLeader]: route('remote', z.tuple([]), (context) => services.windows.isSoundLeader(context.senderId)),
    [channels.idleLoad]: route('remote', z.tuple([schemas.userKey]), (context, userKey) =>
      services.idle.load(context.profileId ?? '', userKey),
    ),
    [channels.idleInput]: route('remote', z.tuple([schemas.userKey, schemas.time]), (context, userKey, at) => {
      services.idle.input(context.profileId ?? '', userKey, at);
    }),
    [channels.idleLock]: route('remote', z.tuple([schemas.userKey, schemas.time]), (context, userKey, last) =>
      services.idle.lock(context.profileId ?? '', userKey, last),
    ),
    [channels.idleOpen]: route('remote', z.tuple([schemas.userKey, schemas.time]), (context, userKey, at) => {
      services.idle.open(context.profileId ?? '', userKey, at);
    }),
    [channels.workstationStatus]: route('remote', z.tuple([]), (context) =>
      services.workstation.status(context.profileId ?? ''),
    ),
    [channels.workstationEnroll]: route('remote', z.tuple([schemas.enrolmentCode]), (context, code) =>
      services.workstation.enroll(context.profileId ?? '', context.origin, code),
    ),
    [channels.workstationSignIn]: route('remote', z.tuple([signInBodySchema]), (context, body) =>
      services.workstation.signIn(context.profileId ?? '', context.origin, body),
    ),
    [channels.profilesList]: route('local', z.tuple([]), () => services.local.profiles()),
    [channels.profilesProbe]: route('local', z.tuple([schemas.url]), (_context, url) => services.local.probe(url)),
    [channels.profilesConnect]: route('local', z.tuple([schemas.id]), (_context, id) => services.local.connect(id)),
    [channels.profilesRemove]: route('local', z.tuple([schemas.id]), (_context, id) => {
      services.local.remove(id);
    }),
    [channels.trustModel]: route('local', z.tuple([]), () => services.local.trustModel()),
    [channels.trustAccept]: route('local', z.tuple([schemas.id, schemas.name]), (_context, promptId, name) =>
      services.local.acceptTrust(promptId, name),
    ),
    [channels.trustReject]: route('local', z.tuple([schemas.id]), (_context, promptId) => {
      services.local.rejectTrust(promptId);
    }),
    [channels.offlineState]: route('local', z.tuple([]), () => services.local.offlineState()),
    [channels.offlineRetry]: route('local', z.tuple([]), () => services.local.retryNow()),
    [channels.about]: route('local', z.tuple([]), () => services.local.about()),
    [channels.profilesDiscover]: route('local', z.tuple([]), () => services.local.discover()),
    [channels.workstationView]: route('local', z.tuple([]), () => services.local.workstation()),
    [channels.workstationEnrollLocal]: route('local', z.tuple([schemas.enrolmentCode]), (_context, code) =>
      services.local.enrollWorkstation(code),
    ),
    [channels.kioskExit]: route('local', z.tuple([schemas.login, schemas.password]), (context, login, password) =>
      services.kiosk.exit(context.senderId, login, password),
    ),
    [channels.kioskCancel]: route('local', z.tuple([]), (context) => {
      services.kiosk.cancel(context.senderId);
    }),
  };
  return routes as unknown as Partial<Record<(typeof channels)[keyof typeof channels], Route>>;
}
