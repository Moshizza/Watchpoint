import type { CameraCapabilities, PtzRequest } from './api.ts';
import { judge, judgeRefusal, type Trouble } from './player.ts';

/** Who has the camera, as the node says it on the connection (spec VID §7). */
export interface Holder {
  /** Nobody has it: null. */
  readonly by: string | null;
  readonly until: string | null;
  readonly mine: boolean;
}

export interface PtzState {
  readonly kind: 'connecting' | 'ready' | 'waiting' | 'ended';
  readonly trouble?: Trouble;
  readonly holder?: Holder;
  /** What the camera did not do the last time. */
  readonly refused?: string;
}

export interface Direction {
  /** −1 (left) to 1. */
  readonly pan: number;
  /** −1 (down) to 1. */
  readonly tilt: number;
  /** −1 (out) to 1. */
  readonly zoom: number;
}

export interface Ptz {
  /** Moves like this until the next word; standing still ends it. */
  move(direction: Direction): void;
  /** One operation. */
  send(request: PtzRequest): void;
  /** Ends it. `letGo`: the next one need not wait. */
  dispose(letGo: boolean): void;
}

/** The node passes 10 moves a second on. */
export const paceMs = 100;
/** A camera stops 1 s after the last word, so a move that goes on is said again. */
export const againMs = 400;
const firstPauseMs = 1_000;
const longestPauseMs = 30_000;

const still = ({ pan, tilt, zoom }: Direction) => pan === 0 && tilt === 0 && zoom === 0;
const round = (value: number) => Math.round(value * 100) / 100;

export const canMove = (can: CameraCapabilities | undefined): boolean => (can?.ptz.length ?? 0) > 0;

/** Keeps the connection that moves one camera. What was held when it broke does not go on by itself: the hand has to ask again. */
export function createPtz(options: { requestAddress(): Promise<string>; onState(state: PtzState): void }): Ptz {
  let socket: WebSocket | undefined;
  let state: PtzState = { kind: 'connecting' };
  let disposed = false;
  let pause = firstPauseMs;
  let retry: ReturnType<typeof setTimeout> | undefined;
  let next: ReturnType<typeof setTimeout> | undefined;
  let moving: Direction | undefined;
  let saidAt = -Infinity;
  /** What was held when it was refused or cut: it counts again after the hand let go. */
  let blocked = false;
  /** Asked for while the first connection opens. */
  let first: PtzRequest | undefined;

  const tell = (change: Partial<PtzState>) => {
    state = { ...state, ...change };
    options.onState(state);
  };
  const say = (request: PtzRequest) => {
    if (socket?.readyState === WebSocket.OPEN) {
      socket.send(JSON.stringify(request));
    }
  };
  const halt = () => {
    clearTimeout(next);
    moving = undefined;
  };
  const forget = () => {
    const { refused, ...rest } = state;
    if (refused !== undefined) {
      state = rest;
      options.onState(state);
    }
  };
  const go = () => {
    clearTimeout(next);
    if (moving === undefined) {
      return;
    }
    const early = saidAt + paceMs - Date.now();
    if (early > 0) {
      next = setTimeout(go, early);
      return;
    }
    saidAt = Date.now();
    say({ action: 'move', pan: round(moving.pan), tilt: round(moving.tilt), zoom: round(moving.zoom) });
    next = setTimeout(go, againMs);
  };
  const lost = ({ again, trouble }: { again: boolean; trouble: Trouble }) => {
    blocked ||= moving !== undefined;
    first = undefined;
    halt();
    socket = undefined;
    // Who had the camera is not known any more.
    state = { kind: again ? 'waiting' : 'ended', trouble };
    options.onState(state);
    if (!again) {
      return;
    }
    retry = setTimeout(() => void connect(), pause * (0.8 + Math.random() * 0.4));
    pause = Math.min(pause * 2, longestPauseMs);
  };
  const hear = (data: unknown) => {
    const message = JSON.parse(String(data)) as ({ type: 'state' } & Holder) | { type: 'error'; error: string };
    if (message.type === 'state') {
      const { by, until, mine } = message;
      tell({ holder: { by, until, mine } });
      if (mine || by === null) {
        forget();
      }
    } else {
      blocked ||= moving !== undefined;
      halt();
      tell({ refused: message.error });
    }
  };
  const connect = async () => {
    let address: string;
    try {
      address = await options.requestAddress();
    } catch (error) {
      if (!disposed) {
        lost(judgeRefusal(error));
      }
      return;
    }
    if (disposed) {
      return;
    }
    const mine = new WebSocket(address);
    socket = mine;
    mine.onopen = () => {
      pause = firstPauseMs;
      state = { kind: 'ready' };
      options.onState(state);
      if (first !== undefined) {
        say(first);
        first = undefined;
      }
    };
    mine.onmessage = (event) => {
      hear(event.data);
    };
    mine.onclose = (event) => {
      lost(judge(event.reason === '' ? { kind: 'lost' } : { kind: 'closed', reason: event.reason }));
    };
  };
  options.onState(state);
  void connect();

  return {
    move(direction) {
      if (still(direction)) {
        blocked = false;
        if (moving !== undefined) {
          halt();
          say({ action: 'stop' });
        }
      } else if (!blocked && state.kind === 'ready') {
        if (moving === undefined) {
          forget();
        }
        moving = direction;
        go();
      }
    },
    send(request) {
      forget();
      halt();
      if (state.kind === 'connecting') {
        first = request;
      } else {
        say(request);
      }
    },
    dispose(letGo) {
      disposed = true;
      clearTimeout(retry);
      halt();
      if (letGo && state.holder?.mine === true) {
        say({ action: 'release' });
      }
      if (socket !== undefined) {
        socket.onopen = socket.onmessage = socket.onclose = null;
        socket.close();
      }
    },
  };
}
