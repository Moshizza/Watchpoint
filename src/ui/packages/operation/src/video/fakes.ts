import { vi } from 'vitest';

/** The parts of a browser a stream needs, for tests: what happens is decided by the test. */
export class FakeSocket {
  static all: FakeSocket[] = [];
  static get last(): FakeSocket {
    return FakeSocket.all.at(-1) as FakeSocket;
  }

  binaryType = '';
  onopen: (() => void) | null = null;
  onmessage: ((event: { data: unknown }) => void) | null = null;
  onclose: ((event: { code: number; reason: string }) => void) | null = null;
  readonly sent: { type: string; value: string }[] = [];
  closed = false;

  constructor(readonly url: string) {
    FakeSocket.all.push(this);
  }

  send(text: string): void {
    this.sent.push(JSON.parse(text) as { type: string; value: string });
  }

  close(): void {
    this.closed = true;
  }

  say(type: string, value: string): void {
    this.onmessage?.({ data: JSON.stringify({ type, value }) });
  }

  /** A message of the connection that moves a camera. */
  tell(message: object): void {
    this.onmessage?.({ data: JSON.stringify(message) });
  }

  part(bytes = 8): void {
    this.onmessage?.({ data: new ArrayBuffer(bytes) });
  }

  /** The node ends the connection: with a reason (4000), or it is cut. */
  end(reason?: string): void {
    this.onclose?.(reason === undefined ? { code: 1006, reason: '' } : { code: 4000, reason });
  }
}

export class FakePeer {
  static all: FakePeer[] = [];
  static get last(): FakePeer {
    return FakePeer.all.at(-1) as FakePeer;
  }

  ontrack: ((event: { track: unknown }) => void) | null = null;
  onconnectionstatechange: (() => void) | null = null;
  connectionState = 'new';
  localDescription: { sdp: string } | undefined;
  readonly remote: unknown[] = [];
  readonly transceivers: unknown[] = [];
  closed = false;

  constructor() {
    FakePeer.all.push(this);
  }

  addTransceiver(...args: unknown[]): void {
    this.transceivers.push(args);
  }

  setLocalDescription(): Promise<void> {
    this.localDescription = { sdp: 'my offer' };
    return Promise.resolve();
  }

  setRemoteDescription(description: unknown): Promise<void> {
    this.remote.push(description);
    return Promise.resolve();
  }

  addIceCandidate(candidate: unknown): Promise<void> {
    this.remote.push(candidate);
    return Promise.resolve();
  }

  close(): void {
    this.closed = true;
  }
}

class FakeBuffer {
  updating = false;
  onupdateend: (() => void) | null = null;
  onerror: (() => void) | null = null;
  buffered = { length: 0, start: () => 0, end: () => 0 };
  appended = 0;
  appendBuffer(): void {
    this.appended += 1;
  }
  remove(): void {}
}

export class FakeMediaSource {
  static played: string[] = ['avc1.640029'];
  static all: FakeMediaSource[] = [];
  static isTypeSupported = (type: string) => FakeMediaSource.played.some((codec) => type.includes(codec));
  readyState = 'open';
  onsourceopen: (() => void) | null = null;
  readonly buffers: { type: string; buffer: FakeBuffer }[] = [];

  constructor() {
    FakeMediaSource.all.push(this);
    queueMicrotask(() => this.onsourceopen?.());
  }

  addSourceBuffer(type: string): FakeBuffer {
    const buffer = new FakeBuffer();
    this.buffers.push({ type, buffer });
    return buffer;
  }
}

/** The screen: whether the element is in view, and how many pictures it showed. */
type SizeCallback = (entries: { contentRect: { width: number; height: number } }[]) => void;

export const screenOf = {
  frames: 0,
  observers: new Set<(entries: { isIntersecting: boolean }[]) => void>(),
  sizes: new Map<Element, SizeCallback>(),
  /** Gives the element that holds `inner` another size. */
  resize(inner: Element, width: number, height: number): void {
    for (const [element, tell] of screenOf.sizes) {
      if (element.contains(inner)) {
        tell([{ contentRect: { width, height } }]);
      }
    }
  },
  inView(isIntersecting: boolean): void {
    for (const observer of screenOf.observers) {
      observer([{ isIntersecting }]);
    }
  },
};

/** Puts the false parts in place; `vi.unstubAllGlobals()` and `vi.restoreAllMocks()` take them away. */
export function installFakes(options: { inView?: boolean } = {}): void {
  FakeSocket.all = [];
  FakePeer.all = [];
  FakeMediaSource.all = [];
  FakeMediaSource.played = ['avc1.640029'];
  screenOf.frames = 0;
  screenOf.observers.clear();
  screenOf.sizes.clear();
  vi.stubGlobal(
    'ResizeObserver',
    class {
      private seen: Element | undefined;
      constructor(private readonly callback: SizeCallback) {}
      observe(element: Element) {
        this.seen = element;
        screenOf.sizes.set(element, this.callback);
        this.callback([{ contentRect: { width: 400, height: 225 } }]);
      }
      unobserve(element: Element) {
        screenOf.sizes.delete(element);
      }
      disconnect() {
        if (this.seen !== undefined) {
          screenOf.sizes.delete(this.seen);
        }
      }
    },
  );
  vi.stubGlobal('WebSocket', FakeSocket);
  vi.stubGlobal('RTCPeerConnection', FakePeer);
  vi.stubGlobal('MediaSource', FakeMediaSource);
  vi.stubGlobal(
    'MediaStream',
    class {
      constructor(readonly tracks: unknown[]) {}
    },
  );
  vi.stubGlobal(
    'IntersectionObserver',
    class {
      constructor(private readonly callback: (entries: { isIntersecting: boolean }[]) => void) {}
      observe() {
        screenOf.observers.add(this.callback);
        this.callback([{ isIntersecting: options.inView ?? true }]);
      }
      disconnect() {
        screenOf.observers.delete(this.callback);
      }
    },
  );
  vi.spyOn(URL, 'createObjectURL').mockReturnValue('blob:picture');
  vi.spyOn(URL, 'revokeObjectURL').mockReturnValue(undefined);
  fakeVideo(HTMLVideoElement.prototype);
}

function fakeVideo(prototype: HTMLVideoElement): void {
  const streams = new WeakMap<object, unknown>();
  Object.defineProperties(prototype, {
    srcObject: {
      configurable: true,
      get(this: object) {
        return streams.get(this) ?? null;
      },
      set(this: object, value: unknown) {
        streams.set(this, value);
      },
    },
    videoWidth: { configurable: true, value: 640 },
    videoHeight: { configurable: true, value: 360 },
    play: { configurable: true, value: () => Promise.resolve() },
    load: { configurable: true, value: () => undefined },
    getVideoPlaybackQuality: { configurable: true, value: () => ({ totalVideoFrames: screenOf.frames }) },
  });
}
