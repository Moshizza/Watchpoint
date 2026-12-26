/**
 * VID-I-001 (spec VID §4, §6): the browser of the desktop shows a camera through the real go2rtc, by WebRTC and by MSE, and gets nothing
 * more once the session is gone. The interface has no player yet (T6.06): the page speaks the signalling itself, as the player will.
 */
import { expect, test } from '@playwright/test';
import {
  adminLogin,
  adminPassword,
  ApiDriver,
  launchDesktop,
  reportFailure,
  startNode,
  videoSettings,
  type Desktop,
  type RunningNode,
} from '../../harness/index.ts';

interface Player {
  peer?: RTCPeerConnection;
  video: HTMLVideoElement;
  closed?: string;
}
declare global {
  interface Window {
    players: Record<string, Player>;
  }
}

const viewer = { login: 'viewer', password: 'E2e-Camera-Quay-7!' };

let node: RunningNode;
let desktop: Desktop;

test.beforeEach(async () => {
  node = await startNode({ seed: 'm6-video.json', settings: await videoSettings() });
  desktop = await launchDesktop();
});

test.afterEach(async () => {
  await reportFailure(desktop, node);
  await desktop?.close();
  const errors = (await node?.unexpectedErrors()) ?? [];
  await node?.dispose();
  expect(errors, 'node logged unexpected errors').toEqual([]);
});

/** Opens the live video of a camera in the page, with a ticket of the session the token belongs to. */
const open = (camera: string, token: string, mode: 'webrtc' | 'mse') =>
  desktop.page.evaluate(
    async ([id, bearer, kind]) => {
      const answer = await fetch(`/api/v1/video/cameras/${id}/live`, {
        method: 'POST',
        headers: { authorization: `Bearer ${bearer}`, 'content-type': 'application/json' },
        body: JSON.stringify({ profile: 'main' }),
      });
      if (!answer.ok) {
        throw new Error(`live: ${answer.status} ${await answer.text()}`);
      }
      const { wsUrl } = (await answer.json()) as { wsUrl: string };
      const video = Object.assign(document.createElement('video'), { muted: true, autoplay: true });
      document.body.append(video);
      const player: Player = { video };
      (window.players ??= {})[kind] = player;
      const socket = new WebSocket(new URL(wsUrl, location.href.replace(/^http/, 'ws')));
      socket.binaryType = 'arraybuffer';
      const send = (type: string, value: string) => socket.send(JSON.stringify({ type, value }));
      socket.onclose = (e) => (player.closed = e.reason);
      await new Promise<void>((resolve, reject) => {
        socket.onopen = () => resolve();
        socket.onerror = () => reject(new Error('the connection was refused'));
      });

      if (kind === 'webrtc') {
        const peer = (player.peer = new RTCPeerConnection());
        peer.addTransceiver('video', { direction: 'recvonly' });
        peer.ontrack = (e) => (video.srcObject = new MediaStream([e.track]));
        let ready = Promise.resolve();
        socket.onmessage = (e) => {
          const { type, value } = JSON.parse(e.data as string) as { type: string; value: string };
          if (type === 'webrtc/answer') {
            ready = ready.then(() => peer.setRemoteDescription({ type: 'answer', sdp: value }));
          } else if (type === 'webrtc/candidate') {
            ready = ready.then(() => peer.addIceCandidate({ candidate: value, sdpMid: '0' }));
          }
        };
        await peer.setLocalDescription();
        send('webrtc/offer', peer.localDescription?.sdp ?? '');
        return;
      }

      const source = new MediaSource();
      const waiting: ArrayBuffer[] = [];
      let buffer: SourceBuffer | undefined;
      const next = () => {
        if (buffer && !buffer.updating && waiting.length > 0) {
          buffer.appendBuffer(waiting.shift() as ArrayBuffer);
        }
      };
      video.src = URL.createObjectURL(source);
      socket.onmessage = (e) => {
        if (typeof e.data === 'string') {
          buffer = source.addSourceBuffer((JSON.parse(e.data) as { value: string }).value);
          buffer.onupdateend = next;
        } else {
          waiting.push(e.data as ArrayBuffer);
          next();
        }
      };
      await new Promise((resolve) => source.addEventListener('sourceopen', resolve, { once: true }));
      send('mse', 'avc1.640029,avc1.42E01E');
    },
    [camera, token, mode] as const,
  );

/** What a player has shown, and what the browser has received for it from the media port. */
const look = (mode: 'webrtc' | 'mse') =>
  desktop.page.evaluate(async (kind) => {
    const { peer, video, closed } = window.players[kind] as Player;
    let packets = 0;
    for (const report of (await peer?.getStats())?.values() ?? []) {
      if ((report as { type: string }).type === 'inbound-rtp') {
        packets += (report as { packetsReceived: number }).packetsReceived;
      }
    }
    return { packets, frames: video.getVideoPlaybackQuality().totalVideoFrames, width: video.videoWidth, closed };
  }, mode);

test('VID-I-001 the desktop shows a camera, and nothing more once the session is gone', async () => {
  const admin = await ApiDriver.signIn(adminLogin, adminPassword);
  await admin.post('/api/v1/users', { ...viewer, displayName: viewer.login });
  await admin.grant(viewer.login, ['operate.devices.view', 'video.live']);
  const { items } = await admin.get<{ items: { id: string; type: { id: string } }[] }>('/api/v1/devices?limit=200');
  const camera = items.find((device) => device.type.id === 'video.camera')?.id ?? '';
  await desktop.addSite(node.url);

  // Step 1: both ways show pictures.
  const session = await ApiDriver.signIn(viewer.login, viewer.password);
  const token = (await session.auth.getAccessToken()) ?? '';
  await open(camera, token, 'webrtc');
  await open(camera, token, 'mse');
  await expect.poll(async () => (await look('webrtc')).frames, { timeout: 15_000 }).toBeGreaterThan(10);
  await expect.poll(async () => (await look('mse')).frames, { timeout: 15_000 }).toBeGreaterThan(10);
  expect((await look('webrtc')).width).toBe(320);

  // Step 2: the packets of WebRTC do not come from the node, so this proves that the media port goes on by itself.
  const before = (await look('webrtc')).packets;
  await expect.poll(async () => (await look('webrtc')).packets).toBeGreaterThan(before);

  // Step 3: the session ends. The browser keeps its side open: only go2rtc can stop the packets.
  await session.auth.signOut();
  await expect.poll(async () => (await look('webrtc')).closed).toBe('sessionRevoked');
  await expect.poll(async () => (await look('mse')).closed).toBe('sessionRevoked');
  await desktop.page.waitForTimeout(1_000);
  const after = await look('webrtc');
  await desktop.page.waitForTimeout(5_000);
  expect((await look('webrtc')).packets, 'packets after the end').toBe(after.packets);

  // Step 4: the gateway did not have to be started again for that.
  const { items: gateways } = await admin.get<{ items: { up: boolean; forcedRestarts: number }[] }>(
    '/api/v1/video/gateways',
  );
  expect(gateways).toMatchObject([{ up: true, forcedRestarts: 0 }]);
});
