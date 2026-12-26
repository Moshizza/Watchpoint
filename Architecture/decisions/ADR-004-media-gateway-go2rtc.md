# ADR-004 — Media gateway: go2rtc and an LGPL FFmpeg beside the service

| | |
|---|---|
| Status | Accepted for Linux; Windows, macOS and a real camera are open (§5) |
| Date | 2026-12-25 |
| Task | T0.10 (spike), issue #10 |
| Specs affected | [VID §4, §6, §11, §13](../specs/VID-video.md) |
| Harness | [`tools/spikes/VideoGateway`](../../tools/spikes/VideoGateway/README.md) |

## 1. Context

Browsers do not play RTSP. VID §4 plans go2rtc between the cameras and the clients. The questions:

1. Does Chromium show H.264 and H.265 from RTSP, by WebRTC and by MSE?
2. Can the node end a stream that is already running, when the person loses the session or the right?
3. Can an address make go2rtc run a program or read a file, and how is that prevented?
4. Which programs are shipped, from where, under which licence?

## 2. Options

| Option | Summary |
|---|---|
| A. go2rtc as it comes, its own port open to the clients | Least work; its interface has no notion of a session or a right |
| B. go2rtc on loopback, the node forwards the signalling, media goes straight to the client by WebRTC | VID §4; the node must be able to end what it started |
| C. All media through the node (MSE only) | Ends with the connection; more delay, and all video flows through the service |

## 3. Measurements

go2rtc 1.11.0, FFmpeg n8.1.3 (LGPL build of BtbN), Chromium 159 of Playwright (headless), Ubuntu 24.04. Source: a test picture 640×360,
15 pictures/s, from a second go2rtc by RTSP with a password.

| | WebRTC | MSE | Single picture (`/api/frame.jpeg`) |
|---|---|---|---|
| H.264 | plays | plays (77 pictures in 5 s) | yes |
| H.265 | refused: "codecs not matched"; this Chromium offers VP8, VP9, H.264 and AV1 | go2rtc sends it, Chromium answers "not supported" | yes |

Other browsers and machines can answer differently for H.265: the client has to ask its browser, never assume.

**Ending a viewer.** MSE ends with the socket. WebRTC does not:

| What the node does | Packets that still arrive | go2rtc lists the viewer |
|---|---|---|
| Closes the signalling socket | go on (94 in the 3 s measured) | still |
| Sends a second offer of the same peer on the same socket, with ICE credentials nobody has | 0 from half a second after it, in every run | for about 30 s more |

go2rtc 1.11.0 has no call that ends one viewer. `POST /api/webrtc` (WHEP) leaves nothing to end the stream with.

**Addresses.** With only the modules `api, ws, http, rtsp, webrtc, mp4, mjpeg, mpeg, ffmpeg`, go2rtc refuses `exec:`, `echo:`, `expr:` and `file:`. It accepts
`ffmpeg:<path>`: the module is needed for single pictures, so the node has to check the address before. `mpeg` reads H.264 and MPEG-TS over HTTP (added with
T6.05: the simulator camera sends it).

**Redirects.** go2rtc follows up to ten, also to another host, without the credentials; there is no setting against it.

**Defaults that do not fit a site.** go2rtc asks two STUN servers on the internet, listens on every interface, asks no password on loopback even when one
is set, and `PUT /api/streams` writes the address with its password into the configuration file. Each has a setting or another way (§4).

## 4. Decision

Option B, with these rules:

1. **Configuration**: only the modules above; its interface on a Unix socket (`api.unix_listen`, `api.listen` empty) with a password made at every start (`local_auth`);
   `allow_paths` = `/api`, `/api/streams`, `/api/ws`, `/api/frame.jpeg`; no RTSP listener; `webrtc.ice_servers` empty.
2. **Addresses**: the node lets only `rtsp`, `rtsps`, `http` and `https` through, without spaces and braces. Streams are added with `PATCH`, which writes no
   file, under names nobody can guess.
3. **One way for clients**: `GET /video/v1/ws`. `POST /video/v1/webrtc` is dropped. The node reads the messages and lets through one offer of a client that only receives and one `mse`; the addresses of the client
   are left out, WebRTC connects without them (Chromium 159, Electron 45).
4. **Ending**: the node keeps its socket to go2rtc open until it has sent the second offer. It then watches that go2rtc drops the viewer; if it does not
   within 45 s, the gateway is started again and the other viewers connect again.
5. **No transcoding.** H.265 is passed on; a client that cannot show it is told so.
6. **FFmpeg** is started by go2rtc for single pictures only.

### Programs and licences

Pins (version, SHA-256) are in [`deploy/versions.env`](../../deploy/versions.env), and nowhere else; `tools/ci/fetch-media.sh` downloads, checks and unpacks them.
CI uses the script for tests, and T11.03 uses it to build the installers: both programs go beside `nats-server` in the folder of the binaries.

| Program | Licence | Source | Note |
|---|---|---|---|
| go2rtc 1.11.0 | MIT | Releases of `AlexxIT/go2rtc` | No checksum file in the release: our own SHA-256 |
| FFmpeg n8.1.3 | LGPL-3.0-or-later | `BtbN/FFmpeg-Builds`, archive `lgpl` | Without x264, x265 and fdk-aac. The script refuses a build made with `--enable-gpl` or `--enable-nonfree` |

- An FFmpeg **tag of the last day of a month** is kept for two years, other tags for 14 days; `latest` changes every day. For a longer time we have to keep our own copy.
- **For T11.03**: the packages contain the licence text of FFmpeg (`ffmpeg-LICENSE.txt`, from the script) and of go2rtc, and offer the source of exactly this FFmpeg build.
- **Open for the release**: the build contains OpenH264. We decode only and never encode H.264; whether that is enough for the patents has to be confirmed.

## 5. Consequences and what is open

- The way to end a viewer depends on how go2rtc handles a second offer. It is not a documented promise: a test with the real program has to guard it
  (VID-I-001), and an upgrade of go2rtc is not merged without it.
- **Not tried**: Windows, macOS, Electron itself, a hardware decoder for H.265, a real camera, a client behind another network. They belong to the tryout on real
  machines; the harness takes the address of a camera and the browser. BtbN has no build for macOS, and the go2rtc release has no file for macOS under the names tried.
