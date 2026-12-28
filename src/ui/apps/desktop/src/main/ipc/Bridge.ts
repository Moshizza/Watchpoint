import { z } from 'zod';
import type { Channel } from '../../shared/bridge.ts';
import { localOrigin, originOfUrl } from '../security/Hardening.ts';

/** Who may call a channel: the node UI of the window's profile, or the shell's own pages. */
export type Audience = 'remote' | 'local';

/** What the main process knows about the window that sent a message. */
export interface SenderContext {
  /** The profile whose node is loaded in that window (absent while it shows a local page). */
  profileId: string | undefined;
  /** The origin the window is expected to show: the profile origin, or `app://local`. */
  expectedOrigin: string;
}

export interface InvokeEventLike {
  readonly sender: { readonly id: number };
  readonly senderFrame: { readonly url: string; readonly parent: unknown } | null;
}

export interface IpcMainLike {
  handle(channel: string, listener: (event: InvokeEventLike, ...args: unknown[]) => unknown): void;
}

/** A checked call's sender: its context, the frame's origin and the `webContents` id. */
export type CallContext = SenderContext & { origin: string; senderId: number };

export interface Route<Args extends z.ZodTuple = z.ZodTuple> {
  audience: Audience;
  args: Args;
  handle(context: CallContext, ...args: z.infer<Args>): unknown;
}

export class BridgeRejection extends Error {}

/** Declares a route with typed, validated arguments. */
export function route<Args extends z.ZodTuple>(
  audience: Audience,
  args: Args,
  handle: (context: CallContext, ...args: z.infer<Args>) => unknown,
): Route<Args> {
  return { audience, args, handle };
}

/**
 * Registers the IPC handlers (spec DSK §6 "IPC", DSK-U-011, DSK-U-012). Every call is checked before
 * any handler code runs: the sender must be one of the shell's windows, the message must come from the
 * window's top frame, the frame's origin must be the one the window is expected to show and the one the
 * channel is meant for (node UI or shell pages, never both), and the arguments must match the channel's
 * schema exactly (no extra arguments). Channels without a route are never registered, so they go
 * unanswered.
 */
export function registerBridge(
  ipc: IpcMainLike,
  routes: Partial<Record<Channel, Route>>,
  options: { senderContext(senderId: number): SenderContext | undefined; log?: (message: string) => void },
): void {
  for (const [channel, spec] of Object.entries(routes) as [Channel, Route][]) {
    ipc.handle(channel, async (event, ...args) => {
      const context = checkSender(event, spec.audience, options.senderContext);
      if (context === undefined) {
        options.log?.(
          `ipc: ${channel} refused from ${originOfUrl(event.senderFrame?.url ?? '') ?? 'an unknown origin'}`,
        );
        throw new BridgeRejection('forbidden');
      }
      const parsed = spec.args.safeParse(args);
      if (!parsed.success) {
        options.log?.(`ipc: ${channel} refused: invalid arguments`);
        throw new BridgeRejection('invalid arguments');
      }
      return await spec.handle(context, ...(parsed.data as unknown[]));
    });
  }
}

function checkSender(
  event: InvokeEventLike,
  audience: Audience,
  senderContext: (senderId: number) => SenderContext | undefined,
): CallContext | undefined {
  const frame = event.senderFrame;
  if (frame === null || frame.parent !== null) {
    return undefined;
  }
  const context = senderContext(event.sender.id);
  const origin = originOfUrl(frame.url);
  if (context === undefined || origin === undefined || origin !== context.expectedOrigin) {
    return undefined;
  }
  const isLocal = origin === localOrigin;
  if ((audience === 'local') !== isLocal || (audience === 'remote' && context.profileId === undefined)) {
    return undefined;
  }
  return { ...context, origin, senderId: event.sender.id };
}

/** Argument schemas shared by the routes. */
export const schemas = {
  userKey: z.string().regex(/^[A-Za-z0-9._@-]{1,100}$/),
  token: z.string().min(1).max(8_192),
  url: z.string().min(1).max(2_048),
  id: z.uuid(),
  name: z.string().max(200),
  /** An operation UI route: absolute path (and query), not `//…`, no fragment, backslash or whitespace. */
  route: z.string().regex(/^\/(?:[^/\s#\\][^\s#\\]{0,510})?$/),
  windowOptions: z
    .strictObject({ kind: z.enum(['panel', 'workspace']).optional(), monitor: z.int().min(0).max(15).optional() })
    .optional(),
  title: z.string().min(1).max(200),
  login: z.string().min(1).max(200),
  /** As typed: separators and spaces allowed, normalised by the main process. */
  enrolmentCode: z.string().min(1).max(40),
  password: z.string().min(1).max(1_024),
  body: z.string().max(1_000),
  /** Epoch milliseconds. */
  time: z.int().min(0),
};
