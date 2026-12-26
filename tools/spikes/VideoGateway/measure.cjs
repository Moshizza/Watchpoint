// Spike T0.10 (ADR-004): does a browser show what go2rtc takes from RTSP, by WebRTC and by MSE, and how is a viewer ended?
// Usage: tools/ci/fetch-media.sh linux-amd64 FOLDER, then: node measure.cjs FOLDER [rtsp://a-real-camera] [browser channel, e.g. chrome]
const { spawn } = require('node:child_process');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const { chromium } = require('playwright');

const [folder, realCamera, channel] = process.argv.slice(2);
const exe = process.platform === 'win32' ? '.exe' : '';
const program = (name) => path.resolve(folder, name + exe);
const work = fs.mkdtempSync(path.join(os.tmpdir(), 'wp-video-spike-'));
const api = 'http://127.0.0.1:31984/api';
const sleep = (ms) => new Promise((resolve) => setTimeout(resolve, ms));
const children = [];

function start(name, config) {
  const file = path.join(work, `${name}.yaml`);
  fs.writeFileSync(file, JSON.stringify(config));
  children.push(spawn(program('go2rtc'), ['-config', file], { stdio: 'ignore' }));
}

function picture(encoder) {
  return `exec:${program('ffmpeg')} -loglevel error -re -f lavfi -i testsrc=size=640x360:rate=15 -pix_fmt yuv420p ${encoder} -f rtsp {output}`;
}

async function viewers(stream) {
  const all = await (await fetch(`${api}/streams`)).json(); // nosemgrep: typescript.react.security.react-insecure-request.react-insecure-request (loopback, the gateway started here)
  return all[stream].consumers ?? [];
}

async function open(stream, onMessage) {
  const socket = new WebSocket(`ws://127.0.0.1:31984/api/ws?src=${stream}`);
  socket.binaryType = 'arraybuffer';
  await new Promise((resolve, reject) => { socket.onopen = resolve; socket.onerror = reject; });
  socket.onmessage = (e) => onMessage(typeof e.data === 'string' ? JSON.parse(e.data) : e.data);
  return { close: () => socket.close(), send: (type, value) => socket.readyState === 1 && socket.send(JSON.stringify({ type, value })) };
}

async function webRtc(browser, stream, end) {
  const page = await browser.newPage();
  let answered = false;
  let refusal = '';
  let queue = Promise.resolve();
  const socket = await open(stream, (m) => {
    if (m.type === 'webrtc/answer' && !answered) {
      answered = true;
      queue = queue.then(() => page.evaluate((sdp) => pc.setRemoteDescription({ type: 'answer', sdp }), m.value));
    } else if (m.type === 'webrtc/candidate') {
      queue = queue.then(() => page.evaluate((candidate) => pc.addIceCandidate({ candidate, sdpMid: '0' }), m.value)).catch(() => {});
    } else if (m.type === 'error') {
      refusal = m.value;
    }
  });
  await page.exposeFunction('candidate', (c) => socket.send('webrtc/candidate', c));
  const offer = await page.evaluate(async () => {
    window.video = Object.assign(document.createElement('video'), { muted: true, autoplay: true });
    document.body.append(video);
    window.pc = new RTCPeerConnection();
    pc.addTransceiver('video', { direction: 'recvonly' });
    pc.ontrack = (e) => { video.srcObject = new MediaStream([e.track]); };
    pc.onicecandidate = (e) => e.candidate && candidate(e.candidate.candidate);
    await pc.setLocalDescription(await pc.createOffer());
    return pc.localDescription.sdp;
  });
  const packets = () => page.evaluate(async () => {
    let received = 0;
    (await pc.getStats()).forEach((s) => { if (s.type === 'inbound-rtp') received = s.packetsReceived; });
    return received;
  });
  socket.send('webrtc/offer', offer);
  await sleep(4000);
  const size = await page.evaluate(() => `${video.videoWidth}x${video.videoHeight}`);
  const result = { stream, way: 'WebRTC', received: await packets(), size, refusal };
  if (!refusal && end) {
    if (end === 'socket closed') {
      socket.close();
    } else {
      // The same peer (DTLS fingerprint) with ICE credentials that nobody has: go2rtc restarts ICE and leaves the old path.
      socket.send('webrtc/offer', offer.replace(/a=ice-ufrag:.*/g, 'a=ice-ufrag:gone').replace(/a=ice-pwd:.*/g, `a=ice-pwd:${'x'.repeat(24)}`));
    }
    await sleep(500);
    const before = await packets();
    await sleep(3000);
    Object.assign(result, { end, packetsAfterHalfASecond: (await packets()) - before });
    const from = Date.now();
    while (end !== 'socket closed' && (await viewers(stream)).length > 0 && Date.now() - from < 45000) {
      await sleep(500);
    }
    result.viewersListedAfter = `${(await viewers(stream)).length} after ${Math.round((Date.now() - from) / 1000) + 4} s`;
  }
  await page.close();
  return result;
}

async function mse(browser, stream, codecs) {
  const page = await browser.newPage();
  let type = '';
  let supported = false;
  let queue = Promise.resolve();
  const socket = await open(stream, (m) => {
    if (m.type === 'mse') {
      type = m.value;
      queue = queue.then(async () => {
        supported = await page.evaluate(async (t) => {
          if (!MediaSource.isTypeSupported(t)) return false;
          window.video = Object.assign(document.createElement('video'), { muted: true });
          const source = new MediaSource();
          video.src = URL.createObjectURL(source);
          await new Promise((resolve) => { source.onsourceopen = resolve; });
          window.buffer = source.addSourceBuffer(t);
          buffer.mode = 'segments';
          video.play().catch(() => {});
          return true;
        }, type);
      });
    } else if (m instanceof ArrayBuffer) {
      const data = Buffer.from(m).toString('base64');
      queue = queue.then(() => supported && page.evaluate(async (d) => {
        if (buffer.updating) await new Promise((resolve) => buffer.addEventListener('updateend', resolve, { once: true }));
        buffer.appendBuffer(Uint8Array.from(atob(d), (c) => c.charCodeAt(0)));
      }, data)).catch(() => {});
    }
  });
  socket.send('mse', codecs);
  await sleep(5000);
  const frames = supported ? await page.evaluate(() => video.getVideoPlaybackQuality().totalVideoFrames) : 0;
  socket.close();
  await sleep(1000);
  const left = (await viewers(stream)).filter((c) => c.format_name === 'mse/fmp4').length;
  await page.close();
  return { stream, way: 'MSE', type, supported, frames, viewersListedAfterClose: left };
}

(async () => {
  start('camera', {
    api: { listen: '127.0.0.1:21984' }, rtsp: { listen: '127.0.0.1:21554' }, webrtc: { listen: '' },
    streams: { h264: picture('-c:v libopenh264 -b:v 800k -g 30'), h265: picture('-c:v libkvazaar -kvazaar-params period=32,gop=0,preset=ultrafast') },
  });
  start('gateway', {
    app: { modules: ['api', 'ws', 'http', 'rtsp', 'webrtc', 'mp4', 'mjpeg', 'mpeg', 'ffmpeg'] },
    api: { listen: '127.0.0.1:31984', allow_paths: ['/api', '/api/streams', '/api/ws', '/api/frame.jpeg'] },
    rtsp: { listen: '' }, webrtc: { listen: ':38555', ice_servers: [] }, ffmpeg: { bin: program('ffmpeg') },
  });
  await sleep(1500);
  const sources = realCamera ? { camera: realCamera } : { h264: 'rtsp://127.0.0.1:21554/h264', h265: 'rtsp://127.0.0.1:21554/h265' };
  for (const [name, source] of Object.entries(sources)) {
    await fetch(`${api}/streams?${new URLSearchParams({ name, src: `${source}#backchannel=0` })}`, { method: 'PATCH' });
  }
  const browser = await chromium.launch({ channel });
  console.log('browser', browser.version());
  const refused = [];
  for (const source of ['exec:id', 'echo:id', 'expr:1', 'file:///etc/hostname', 'ffmpeg:/etc/hostname']) {
    const answer = await fetch(`${api}/streams?${new URLSearchParams({ name: 'refused', src: source })}`, { method: 'PATCH' });
    refused.push(`${source} ${answer.status}`);
  }
  console.log('kinds of address:', refused.join(', '));
  for (const name of Object.keys(sources)) {
    const frame = await fetch(`${api}/frame.jpeg?src=${name}`);
    console.log(name, 'picture', frame.status, (await frame.arrayBuffer()).byteLength, 'bytes');
    const results = await Promise.all([
      webRtc(browser, name, 'second offer'),
      mse(browser, name, 'avc1.640029,avc1.42E01E,hvc1.1.6.L153.B0,mp4a.40.2'),
    ]);
    results.push(await webRtc(browser, name, 'socket closed'));
    results.forEach((r) => console.log(JSON.stringify(r)));
  }
  await browser.close();
})().catch((e) => { console.error(e); process.exitCode = 1; }).finally(() => {
  children.forEach((c) => c.kill());
  fs.rmSync(work, { recursive: true, force: true });
});
