import { ApiError, NetworkError } from '@watchpoint/api-client';
import { openConnection, type Connection, type EndCause, type Transport } from './connection.ts';

/** Why there is no picture, in the words the texts know (`video.causes.*`), or the error of the service. */
export type Trouble =
  | {
      readonly kind: 'text';
      readonly key: 'interrupted' | 'still' | 'rightLost' | 'signedOut' | 'cameraGone' | 'failed';
    }
  | { readonly kind: 'error'; readonly error: unknown };

/** The state of a player (spec VID §8). */
export type PlayerState =
  /** Nobody sees it. */
  | { readonly kind: 'idle' }
  | { readonly kind: 'connecting' }
  | { readonly kind: 'playing'; readonly transport: Transport }
  /** It asks again by itself. */
  | { readonly kind: 'waiting'; readonly trouble: Trouble }
  /** Only a person can begin again. */
  | { readonly kind: 'ended'; readonly trouble: Trouble };

export interface PlayerOptions {
  video: HTMLVideoElement;
  /** Asks for a ticket and gives the address with it. */
  requestStream(): Promise<string>;
  onState(state: PlayerState): void;
}

export interface Player {
  /** Plays while it is seen, and lets go of the stream while it is not. */
  setSeen(seen: boolean): void;
  /** A person asks for it again. */
  retry(): void;
  /** Ends it for good. */
  dispose(): void;
}

const firstPauseMs = 1_000;
const longestPauseMs = 30_000;
/** A stream that played this long was a good one: the pauses begin again with the shortest. */
export const goodMs = 10_000;

const text = (key: Extract<Trouble, { kind: 'text' }>['key']): Trouble => ({ kind: 'text', key });

/** After these the node would only refuse again (VID §6). */
const final: Record<string, Trouble> = {
  rightLost: text('rightLost'),
  sessionRevoked: text('signedOut'),
  cameraGone: text('cameraGone'),
  protocol: text('failed'),
};
/** Errors that pass by themselves: the camera, its system or the gateway comes back, another tile closes. */
const passing = new Set([
  'video.camera.offline',
  'video.camera.signin_refused',
  'video.source.failed',
  'video.gateway.unavailable',
  'video.limit.reached',
]);

/** Whether to ask again, and what to say. */
export function judge(cause: EndCause): { again: boolean; trouble: Trouble } {
  switch (cause.kind) {
    case 'closed': {
      const trouble = final[cause.reason];
      return trouble === undefined ? { again: true, trouble: text('interrupted') } : { again: false, trouble };
    }
    case 'error':
      return {
        again: passing.has(cause.code),
        trouble: { kind: 'error', error: new ApiError({ status: 0, code: cause.code }) },
      };
    case 'still':
      return { again: true, trouble: text('still') };
    case 'lost':
      return { again: true, trouble: text('interrupted') };
  }
}

export function judgeRefusal(error: unknown): { again: boolean; trouble: Trouble } {
  const again =
    error instanceof NetworkError ||
    (error instanceof ApiError && (passing.has(error.code) || error.status === 429 || error.status >= 500));
  return { again, trouble: { kind: 'error', error } };
}

/** Keeps one camera on one video element: a ticket for every try, growing pauses, nothing while nobody looks. */
export function createPlayer(options: PlayerOptions): Player {
  const { video, onState } = options;
  let seen = false;
  let disposed = false;
  let stopped = false;
  let pause = firstPauseMs;
  let timer: ReturnType<typeof setTimeout> | undefined;
  /** The request that counts; the answer to any other is dropped, with its ticket. */
  let asking: object | undefined;
  let connection: Connection | undefined;

  const letGo = () => {
    clearTimeout(timer);
    asking = undefined;
    connection?.close();
    connection = undefined;
  };
  const settle = ({ again, trouble }: { again: boolean; trouble: Trouble }) => {
    if (!again) {
      stopped = true;
      onState({ kind: 'ended', trouble });
      return;
    }
    onState({ kind: 'waiting', trouble });
    // Not all at the same moment when a node comes back.
    timer = setTimeout(() => void start(), pause * (0.8 + Math.random() * 0.4));
    pause = Math.min(pause * 2, longestPauseMs);
  };
  const start = async () => {
    const request = {};
    asking = request;
    let address: string;
    try {
      address = await options.requestStream();
    } catch (error) {
      if (asking === request) {
        asking = undefined;
        settle(judgeRefusal(error));
      }
      return;
    }
    if (asking !== request) {
      return;
    }
    asking = undefined;
    let playingSince: number | undefined;
    connection = openConnection(address, video, {
      onPicture(transport) {
        playingSince ??= Date.now();
        onState({ kind: 'playing', transport });
      },
      onEnd(cause) {
        connection = undefined;
        if (playingSince !== undefined && Date.now() - playingSince >= goodMs) {
          pause = firstPauseMs;
        }
        settle(judge(cause));
      },
    });
  };
  const begin = () => {
    pause = firstPauseMs;
    stopped = false;
    onState({ kind: 'connecting' });
    void start();
  };

  return {
    setSeen(next) {
      if (disposed || next === seen) {
        return;
      }
      seen = next;
      if (stopped) {
        // What only a person can begin again does not begin by looking away and back.
        return;
      }
      if (seen) {
        begin();
      } else {
        letGo();
        onState({ kind: 'idle' });
      }
    },
    retry() {
      if (!disposed && seen) {
        letGo();
        begin();
      }
    },
    dispose() {
      disposed = true;
      letGo();
    },
  };
}
