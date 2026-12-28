/**
 * One stream over one ticket (spec VID §4, §6): WebRTC first, MSE on the same connection when that shows no picture. It knows nothing of
 * tickets, of trying again or of the screen; `player.ts` does.
 */

/** Close code of a stream the node ended; the reason says why. */
const ended = 4000;

/** WebRTC has this long for its first picture (codec, blocked UDP); then MSE is asked for. */
export const fallbackMs = 5_000;
/** MSE has this long. */
export const mseMs = 10_000;
/** A picture that stands still for this long is not live any more. */
export const stillMs = 5_000;
const lookEveryMs = 500;

/** What the picture may lag behind before it jumps to the newest part, and what is kept of the past, in seconds. */
const maxLagS = 2;
const keepS = 10;
/** Parts that wait for the decoder; more means that it does not keep up. */
const maxWaiting = 200;

/** What go2rtc can send by MSE; the browser says which of them it plays. Only pictures: sound is not asked for. */
const videoCodecs = ['avc1.640029', 'avc1.64002A', 'avc1.640033', 'hvc1.1.6.L153.B0'];

export type Transport = 'webrtc' | 'mse';

/** Why there is no picture: a reason of the node (VID §6), one of its error codes, or what was seen here. */
export type EndCause =
  | { readonly kind: 'closed'; readonly reason: string }
  | { readonly kind: 'error'; readonly code: string }
  | { readonly kind: 'lost' }
  | { readonly kind: 'still' };

export interface ConnectionEvents {
  /** The first picture is there. */
  onPicture(transport: Transport): void;
  /** Once, unless the caller closed it. Everything is released and the element is empty by then. */
  onEnd(cause: EndCause): void;
}

export interface Connection {
  close(): void;
}

/** Empties a video element: nothing of the last picture stays. */
export function emptyVideo(video: HTMLVideoElement): void {
  video.srcObject = null;
  video.removeAttribute('src');
  delete video.dataset['transport'];
  video.load();
}

/** Opens the stream behind `url`, which holds the ticket: it is used here once and kept nowhere. */
export function openConnection(url: string, video: HTMLVideoElement, events: ConnectionEvents): Connection {
  const socket = new WebSocket(url);
  socket.binaryType = 'arraybuffer';
  let over = false;
  let transport: Transport | undefined;
  let peer: RTCPeerConnection | undefined;
  let stopMse: (() => void) | undefined;
  let onPart: ((part: ArrayBuffer) => void) | undefined;
  let onMseType: ((type: string) => void) | undefined;
  /** An offer without an answer: the next error can still be about it. */
  let offerOpen = false;
  let signalled = Promise.resolve();
  let shown = false;
  let frames = 0;
  let since = Date.now();

  const release = () => {
    over = true;
    clearInterval(watch);
    peer?.close();
    stopMse?.();
    onPart = onMseType = undefined;
    socket.onopen = socket.onmessage = socket.onclose = null;
    socket.close();
    emptyVideo(video);
  };
  const end = (cause: EndCause) => {
    if (!over) {
      release();
      events.onEnd(cause);
    }
  };
  const send = (type: string, value: string) => {
    socket.send(JSON.stringify({ type, value }));
  };
  const begin = (next: Transport) => {
    transport = next;
    shown = false;
    since = Date.now();
    frames = video.getVideoPlaybackQuality().totalVideoFrames;
  };
  // Without this an element that may not play by itself would only stand still, which the watch sees.
  const play = () => {
    void Promise.resolve(video.play()).catch(() => undefined);
  };

  const startMse = () => {
    peer?.close();
    peer = undefined;
    emptyVideo(video);
    const codecs =
      typeof MediaSource === 'undefined'
        ? []
        : videoCodecs.filter((codec) => MediaSource.isTypeSupported(`video/mp4; codecs="${codec}"`));
    if (codecs.length === 0) {
      end({ kind: 'error', code: 'video.codec.unsupported' });
      return;
    }
    begin('mse');
    const source = new MediaSource();
    const address = URL.createObjectURL(source);
    const waiting: ArrayBuffer[] = [];
    let buffer: SourceBuffer | undefined;
    const next = () => {
      if (over || buffer === undefined || buffer.updating || source.readyState !== 'open') {
        return;
      }
      const ranges = buffer.buffered;
      if (ranges.length > 0) {
        const newest = ranges.end(ranges.length - 1);
        if (newest - video.currentTime > maxLagS) {
          video.currentTime = newest - 0.2;
        }
        if (newest - ranges.start(0) > 2 * keepS) {
          buffer.remove(0, newest - keepS);
          return;
        }
      }
      const part = waiting.shift();
      if (part !== undefined) {
        try {
          buffer.appendBuffer(part);
        } catch {
          end({ kind: 'error', code: 'video.source.failed' });
        }
      }
    };
    stopMse = () => {
      waiting.length = 0;
      URL.revokeObjectURL(address);
    };
    onPart = (part) => {
      if (waiting.push(part) > maxWaiting) {
        end({ kind: 'lost' });
        return;
      }
      next();
    };
    source.onsourceopen = () => {
      source.onsourceopen = null;
      URL.revokeObjectURL(address);
      if (!over) {
        send('mse', codecs.join(','));
      }
    };
    onMseType = (type) => {
      if (buffer !== undefined || source.readyState !== 'open') {
        return;
      }
      try {
        buffer = source.addSourceBuffer(type);
      } catch {
        end({ kind: 'error', code: 'video.codec.unsupported' });
        return;
      }
      buffer.onupdateend = next;
      buffer.onerror = () => {
        end({ kind: 'error', code: 'video.source.failed' });
      };
      next();
    };
    video.src = address;
    play();
  };

  const startWebRtc = async () => {
    if (typeof RTCPeerConnection === 'undefined') {
      startMse();
      return;
    }
    begin('webrtc');
    const mine = new RTCPeerConnection();
    peer = mine;
    mine.addTransceiver('video', { direction: 'recvonly' });
    mine.ontrack = (event) => {
      if (peer === mine) {
        video.srcObject = new MediaStream([event.track]);
        play();
      }
    };
    mine.onconnectionstatechange = () => {
      if (peer === mine && mine.connectionState === 'failed') {
        startMse();
      }
    };
    await mine.setLocalDescription();
    if (peer === mine) {
      offerOpen = true;
      send('webrtc/offer', mine.localDescription?.sdp ?? '');
    }
  };

  const onText = (type: string, value: string) => {
    switch (type) {
      case 'webrtc/answer':
      case 'webrtc/candidate': {
        offerOpen &&= type !== 'webrtc/answer';
        const mine = peer;
        if (mine === undefined) {
          return;
        }
        signalled = signalled
          .then(() =>
            peer !== mine
              ? undefined
              : type === 'webrtc/answer'
                ? mine.setRemoteDescription({ type: 'answer', sdp: value })
                : mine.addIceCandidate({ candidate: value, sdpMid: '0' }),
          )
          // Without a picture MSE comes by itself.
          .catch(() => undefined);
        return;
      }
      case 'mse':
        onMseType?.(value);
        return;
      case 'error':
        if (transport === 'webrtc') {
          offerOpen = false;
          startMse();
        } else if (offerOpen) {
          offerOpen = false;
        } else {
          end({ kind: 'error', code: value });
        }
        return;
      default:
    }
  };

  // Pictures are counted: "connected" does not say that any are shown.
  const watch = setInterval(() => {
    if (transport === undefined) {
      if (Date.now() - since > mseMs) {
        end({ kind: 'lost' });
      }
      return;
    }
    const now = video.getVideoPlaybackQuality().totalVideoFrames;
    // An element that was emptied counts from 0 again.
    frames = Math.min(frames, now);
    if (now > frames) {
      frames = now;
      since = Date.now();
      if (!shown) {
        shown = true;
        video.dataset['transport'] = transport;
        events.onPicture(transport);
      }
      return;
    }
    const waited = Date.now() - since;
    if (shown) {
      if (waited >= stillMs) {
        end({ kind: 'still' });
      }
    } else if (transport === 'webrtc') {
      if (waited >= fallbackMs) {
        startMse();
      }
    } else if (waited >= mseMs) {
      end({ kind: 'error', code: 'video.source.failed' });
    }
  }, lookEveryMs);

  socket.onopen = () => {
    startWebRtc().catch(() => {
      if (!over) {
        startMse();
      }
    });
  };
  socket.onmessage = (event: MessageEvent<string | ArrayBuffer>) => {
    if (typeof event.data !== 'string') {
      onPart?.(event.data);
      return;
    }
    const { type, value } = JSON.parse(event.data) as { type: string; value: string };
    onText(type, value);
  };
  socket.onclose = (event) => {
    end(event.code === ended ? { kind: 'closed', reason: event.reason } : { kind: 'lost' });
  };
  return {
    close() {
      if (!over) {
        release();
      }
    },
  };
}
