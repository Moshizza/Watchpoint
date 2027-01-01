import { ApiError, NetworkError } from '@watchpoint/api-client';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { FakeMediaSource, FakePeer, FakeSocket, installFakes, screenOf } from './fakes.ts';
import { createPlayer, judge, type Player, type PlayerState } from './player.ts';

let states: PlayerState[];
let video: HTMLVideoElement;
let requestStream: ReturnType<typeof vi.fn<() => Promise<string>>>;
let player: Player;

const now = () => states.at(-1);
const wait = (ms: number) => vi.advanceTimersByTimeAsync(ms);
/** Time passes and the pictures go on. */
const plays = async (ms: number) => {
  for (let at = 0; at < ms; at += 500) {
    screenOf.frames += 7;
    await wait(500);
  }
};
const opens = async () => {
  await wait(0);
  FakeSocket.last.onopen?.();
  await wait(0);
};
const byWebRtc = async () => {
  await opens();
  FakeSocket.last.say('webrtc/answer', 'answer');
  FakePeer.last.ontrack?.({ track: 'the track' });
  await plays(1_000);
};

beforeEach(() => {
  vi.useFakeTimers();
  vi.spyOn(Math, 'random').mockReturnValue(0.5);
  installFakes();
  states = [];
  video = document.createElement('video');
  let tickets = 0;
  requestStream = vi.fn(() => Promise.resolve(`wss://wp.test/video/v1/ws?ticket=t${++tickets}`));
  player = createPlayer({ video, requestStream, onState: (state) => states.push(state) });
});

afterEach(() => {
  player.dispose();
  vi.useRealTimers();
  vi.unstubAllGlobals();
  vi.restoreAllMocks();
});

describe('VID-U-036 WebRTC', () => {
  it('VID-U-036 asks for a ticket, sends an offer that only receives pictures and plays with the first picture', async () => {
    player.setSeen(true);
    expect(now()).toEqual({ kind: 'connecting' });
    await opens();
    expect(FakeSocket.last.url).toBe('wss://wp.test/video/v1/ws?ticket=t1');
    expect(FakePeer.last.transceivers).toEqual([['video', { direction: 'recvonly' }]]);
    expect(FakeSocket.last.sent).toEqual([{ type: 'webrtc/offer', value: 'my offer' }]);

    FakeSocket.last.say('webrtc/answer', 'their answer');
    FakeSocket.last.say('webrtc/candidate', 'a way');
    await wait(0);
    expect(FakePeer.last.remote).toEqual([
      { type: 'answer', sdp: 'their answer' },
      { candidate: 'a way', sdpMid: '0' },
    ]);
    FakePeer.last.ontrack?.({ track: 'the track' });
    await wait(1_000);
    expect(now()).toEqual({ kind: 'connecting' });
    await plays(500);
    expect(now()).toEqual({ kind: 'playing', transport: 'webrtc' });
    expect(video.dataset['transport']).toBe('webrtc');
  });
});

describe('VID-U-037 the fallback to MSE', () => {
  const playsByMse = async () => {
    expect(FakePeer.last.closed).toBe(true);
    expect(FakeSocket.all).toHaveLength(1);
    expect(FakeSocket.last.sent.at(-1)).toEqual({ type: 'mse', value: 'avc1.640029' });
    FakeSocket.last.say('mse', 'video/mp4; codecs="avc1.640029"');
    FakeSocket.last.part();
    expect(FakeMediaSource.all[0]?.buffers[0]).toMatchObject({
      type: 'video/mp4; codecs="avc1.640029"',
      buffer: { appended: 1 },
    });
    await plays(500);
    expect(now()).toEqual({ kind: 'playing', transport: 'mse' });
  };

  it('VID-U-037 comes after 5 s without a picture, over the same connection', async () => {
    player.setSeen(true);
    await opens();
    FakeSocket.last.say('webrtc/answer', 'answer');
    await wait(4_500);
    expect(FakeSocket.last.sent).toHaveLength(1);
    await wait(1_000);
    await playsByMse();
  });

  it('VID-U-037 comes at once when the codec does not go by WebRTC, or its way fails', async () => {
    player.setSeen(true);
    await opens();
    FakeSocket.last.say('error', 'video.codec.unsupported');
    await wait(0);
    await playsByMse();
    player.setSeen(false);

    installFakes();
    player.setSeen(true);
    await byWebRtc();
    FakePeer.last.connectionState = 'failed';
    FakePeer.last.onconnectionstatechange?.();
    await wait(0);
    await playsByMse();
  });

  it('VID-U-037 does not take a late refusal of the offer for one of MSE', async () => {
    player.setSeen(true);
    await opens();
    await wait(5_500);
    FakeSocket.last.say('error', 'video.codec.unsupported');
    await playsByMse();
  });

  it.each([
    ['the browser plays none of the formats', () => (FakeMediaSource.played = [])],
    ['the format of the camera is none of them', () => undefined],
  ])('VID-U-037 says so and does not try again when %s', async (_, given) => {
    given();
    player.setSeen(true);
    await opens();
    FakeSocket.last.say('error', 'video.codec.unsupported');
    await wait(0);
    FakeSocket.last.say('error', 'video.codec.unsupported');
    expect(now()).toMatchObject({ kind: 'ended', trouble: { error: { code: 'video.codec.unsupported' } } });
    await wait(120_000);
    expect(requestStream).toHaveBeenCalledTimes(1);
  });
});

describe('VID-U-038 trying again, and nothing while nobody looks', () => {
  it('VID-U-038 asks for a new ticket after growing pauses, 30 s at most, and begins with the shortest after a good stream', async () => {
    requestStream.mockRejectedValue(new NetworkError('down'));
    player.setSeen(true);
    await wait(0);
    expect(now()).toMatchObject({ kind: 'waiting' });
    for (const [index, pause] of [1_000, 2_000, 4_000, 8_000, 16_000, 30_000, 30_000].entries()) {
      await wait(pause - 1);
      expect(requestStream).toHaveBeenCalledTimes(index + 1);
      await wait(1);
      expect(requestStream).toHaveBeenCalledTimes(index + 2);
    }

    requestStream.mockResolvedValue('wss://wp.test/video/v1/ws?ticket=good');
    await wait(30_000);
    await byWebRtc();
    await plays(10_000);
    const asked = requestStream.mock.calls.length;
    FakeSocket.last.end('gatewayLost');
    await wait(1_000);
    expect(requestStream).toHaveBeenCalledTimes(asked + 1);
  });

  it.each(['sessionEnded', 'gatewayLost', 'shutdown', 'unconfirmed', undefined])(
    'VID-U-038 tries again after %s',
    async (why) => {
      player.setSeen(true);
      await byWebRtc();
      FakeSocket.last.end(why);
      expect(now()).toMatchObject({ kind: 'waiting', trouble: { key: 'interrupted' } });
      await wait(1_000);
      await byWebRtc();
      expect(FakeSocket.last.url).toContain('ticket=t2');
      expect(now()).toMatchObject({ kind: 'playing' });
    },
  );

  it.each([
    ['rightLost', 'rightLost'],
    ['sessionRevoked', 'signedOut'],
    ['cameraGone', 'cameraGone'],
    ['protocol', 'failed'],
  ])('VID-U-038 leaves it to the person after %s', async (why, key) => {
    player.setSeen(true);
    await byWebRtc();
    FakeSocket.last.end(why);
    expect(now()).toEqual({ kind: 'ended', trouble: { kind: 'text', key } });
    await wait(120_000);
    player.setSeen(false);
    player.setSeen(true);
    await wait(0);
    expect(requestStream).toHaveBeenCalledTimes(1);
    expect(now()).toMatchObject({ kind: 'ended' });
    player.retry();
    await byWebRtc();
    expect(now()).toMatchObject({ kind: 'playing' });
  });

  it.each([
    [403, 'common.forbidden', 'ended'],
    [404, 'registry.device.not_found', 'ended'],
    [422, 'video.camera.no_provider', 'ended'],
    [503, 'video.camera.offline', 'waiting'],
    [429, 'video.limit.reached', 'waiting'],
    [500, 'common.internal', 'waiting'],
  ])('VID-U-038 a refusal %i %s of the ticket: %s', async (status, code, kind) => {
    requestStream.mockRejectedValue(new ApiError({ status, code }));
    player.setSeen(true);
    await wait(0);
    expect(now()).toMatchObject({ kind, trouble: { error: { code } } });
  });

  it('VID-U-038 lets go of the stream out of sight, and asks for a new one in sight', async () => {
    player.setSeen(true);
    await byWebRtc();
    const { last } = FakeSocket;
    player.setSeen(false);
    expect(now()).toEqual({ kind: 'idle' });
    expect([last.closed, FakePeer.last.closed]).toEqual([true, true]);
    await wait(60_000);
    expect(requestStream).toHaveBeenCalledTimes(1);
    player.setSeen(true);
    await byWebRtc();
    expect(FakeSocket.last.url).toContain('ticket=t2');
  });

  it('VID-U-038 does not use a ticket that comes when nobody looks any more', async () => {
    let answer: (url: string) => void = () => undefined;
    requestStream.mockReturnValueOnce(new Promise((resolve) => (answer = resolve)));
    player.setSeen(true);
    player.setSeen(false);
    answer('wss://wp.test/video/v1/ws?ticket=late');
    await wait(0);
    expect(FakeSocket.all).toHaveLength(0);
  });
});

describe('VID-U-127 a picture is live or not there', () => {
  it.each(['webrtc', 'mse'])('VID-U-127 takes a picture away that stands still for 5 s (%s)', async (transport) => {
    player.setSeen(true);
    if (transport === 'mse') {
      await opens();
      FakeSocket.last.say('error', 'video.source.failed');
      await wait(0);
      await plays(1_000);
    } else {
      await byWebRtc();
    }
    expect(now()).toEqual({ kind: 'playing', transport });
    await wait(4_500);
    expect(now()).toMatchObject({ kind: 'playing' });
    await wait(500);
    expect(now()).toEqual({ kind: 'waiting', trouble: { kind: 'text', key: 'still' } });
    expect([video.srcObject, video.getAttribute('src'), video.dataset['transport']]).toEqual([null, null, undefined]);
    expect(FakeSocket.last.closed).toBe(true);
  });

  it.each(['the node ends it', 'it goes out of sight', 'it is disposed'])(
    'VID-U-127 keeps nothing of it when %s',
    async (how) => {
      player.setSeen(true);
      await byWebRtc();
      expect(video.srcObject).not.toBeNull();
      const { length } = states;
      if (how === 'the node ends it') {
        FakeSocket.last.end('sessionRevoked');
      } else if (how === 'it goes out of sight') {
        player.setSeen(false);
      } else {
        player.dispose();
        await wait(60_000);
        expect(states).toHaveLength(length);
        expect(requestStream).toHaveBeenCalledTimes(1);
      }
      expect(video.srcObject).toBeNull();
      expect([FakeSocket.last.closed, FakePeer.last.closed]).toEqual([true, true]);
    },
  );
});

describe('VID-U-143 a refused password', () => {
  it('VID-U-143 passes by itself: the player asks again and says why it waits', () => {
    const { again, trouble } = judge({ kind: 'error', code: 'video.camera.signin_refused' });
    expect(again).toBe(true);
    expect(trouble).toMatchObject({ kind: 'error', error: { code: 'video.camera.signin_refused' } });
  });
});
