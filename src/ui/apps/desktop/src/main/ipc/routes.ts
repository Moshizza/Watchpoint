import { z } from 'zod';
import { channels, type DesktopInfo } from '../../shared/bridge.ts';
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
  };
  return routes as unknown as Partial<Record<(typeof channels)[keyof typeof channels], Route>>;
}
