# VID — Video

| | |
|---|---|
| Spec id | VID |
| Projects | `src/service/Watchpoint.Video`, `src/ui/packages/video` (`@watchpoint/video`), integration contract additions in `Watchpoint.Integration.Abstractions/Features/Video/` |
| Milestone | M6 |
| Tasks | T6.05 (§4–§7), T6.06 (§8–§9) |
| Event id range | 3300–3359 |
| Spike | T0.10 decision record (go2rtc RTSP → WebRTC in Electron on Windows/Linux/macOS, H.264/H.265) |
| Design docs | [Video](../../docs/modules/video.md) |

## 1. Purpose and scope

Show **live and recorded video from integrated systems** (VMS, NVRs, cameras) without
recording it: stream brokering through a **media gateway** (go2rtc), one-time stream tickets,
rights (live, playback look-back, export, PTZ, unmask), PTZ arbitration, snapshots, exports,
bookmarks, linked video for devices/alarms/synoptics, and the client video UI (tiles, layouts,
playback timeline, PTZ controls, joystick).

Not in scope: recording, video analytics, video walls (later).

## 2. Dependencies

| Uses | Used by |
|---|---|
| K, HST (child process supervision via IHO `ProcessSupervisor`), IRT (connections implementing `IVideoProvider`), INT, REG (cameras, links), MOD (`video.camera` type), RGT (`video.*` permissions), FIL (snapshots, exports), ALM (Snapshot/Bookmark actions), AUD, SEC (stream credentials), go2rtc (MIT) and FFmpeg (LGPL), programs beside the service | UIO (alarm details video, device panels), SYN (camera cones, video tiles), WEB, C-RTSP, C-MILE (M12) |

## 3. Layout

Log event ids: 3300–3359 ([README §8](../README.md#8-observability-conventions)).

```
Watchpoint.Video/
├── Contracts/IVideoService.cs, IVideoPictureService.cs, IGatewayProcess.cs, PtzRequest.cs, CameraExports.cs, VideoEndpoints.cs, VideoErrors.cs, VideoSettings.cs
├── Internal/
│   ├── VideoService.cs (rights, limits, tickets), VideoMetrics.cs
│   ├── Gateway/GatewayMonitor.cs (health, restarts), GatewayFiles.cs (programs, configuration), GatewayClient.cs (one per node; edge gateways M9)
│   ├── Streams/StreamBroker.cs (source, registration, reuse, expiry), Tickets.cs, VideoRights.cs, AccessWatch.cs, Cameras.cs
│   ├── Proxy/Viewers.cs, Viewer.cs, Signalling.cs (/video/v1/ws)
│   ├── Ptz/PtzSessions.cs, PtzSession.cs (/video/v1/ptz; the lock is in Watchpoint.Integrations, IRT §7.8)
│   ├── Exports/ExportService.cs, ExportWorker.cs, ExportStore.cs, ExportFiles.cs, ExportsTopic.cs
│   ├── Pictures/PictureService.cs, PictureFiles.cs, Frames.cs (the alarm actions are in Watchpoint.Alarms, `IAlarmVideoActions`)
│   └── Storage/VideoDbContext.cs (exports)
├── VideoModule.cs, VideoLog.cs
src/ui/packages/operation/src/video/
├── VideoPlayer, player.ts, connection.ts (WebRTC, MSE), judge of what ends; useCameraStream.ts (requests, capabilities), CameraPlayback (tab of a camera), LinkedVideo
├── VideoWall, VideoTile, wall.ts (shapes, layouts, preferences)
├── PlaybackBar, Timeline, line.ts, recording.ts, step.ts (in step)
├── PtzControls, ptz.ts, picturePoint.ts, JoystickPanel, joystick.ts, useJoystick.ts
└── SnapshotDialog, BookmarkDialog, ExportDialog, ExportsPage, exports.ts, saveFile.ts
```

## 4. Media gateway (T6.05)

Measurements and reasons: [ADR-004](../decisions/ADR-004-media-gateway-go2rtc.md).

- **go2rtc** (MIT) and an **LGPL** build of **FFmpeg** are programs beside the service: `<Paths:Binaries>/go2rtc(.exe)` and `ffmpeg(.exe)`, like `nats-server`.
  Version, SHA-256 and origin are in `deploy/versions.env`; `tools/ci/fetch-media.sh` gets them. One gateway per node in M6; edge gateways on remote hosts
  later (`IVideoGateways` lists them).
- The node starts it through the supervisor of HST §7 (`IGatewayProcess`, implemented by the host) with a configuration written at every start: only the modules
  `api, ws, http, rtsp, webrtc, mp4, mjpeg, mpeg, ffmpeg`; its interface is a **Unix socket** in `<Paths:Data>/video` (folder of the service's user only, no TCP port)
  with a password that is new at every start of the node; `api.allow_paths` with the four paths the node uses; no RTSP listener; `webrtc.listen:
  :<Video:WebRtcPort>` (UDP+TCP, default 8555) with `candidates` = node addresses and `Video:WebRtcCandidates` and **no STUN server**; no static streams;
  `log.level: warn`; `ffmpeg.bin` = the shipped FFmpeg, used for single pictures only. When the data folder is too long for the path of a socket, the socket is in
  the folder for temporary files.
- **Health**: `GET /api` every 10 s; three missed answers restart it. An error in the watch itself, or a program that cannot be started, is tried again after 10 s. After a restart the node adds the streams again; viewers connect again with a new ticket.
  For its first 10 s a gateway that does not answer yet is `starting`, and health does not call it down.
  Without the program (log 3302) the node has no video and is otherwise the same.
- **No transcoding.** H.265 is passed on; a client that cannot show it is told so and may take another profile.
- Streams are added with `PATCH /api/streams?name=<random>&src=<source>` (`PUT` would write the address into the configuration file); removed when unused for
  `Video:StreamIdleTimeout` (60 s after the last viewer leaves). Only `rtsp`, `rtsps`, `http` and `https` addresses without user, fragment,
  spaces, braces and backslashes are passed on: go2rtc knows kinds and options that start programs or read files. The name is random and new for every stream.
- **Redirects**: go2rtc follows up to ten of a camera, also to another host, and has no setting against it. It does not send the credentials to another host, and
  the kinds of address after a redirect are those of the module that follows it (HTTP or RTSP).
- Clients never talk to go2rtc directly. The node has **one endpoint**, `GET /video/v1/ws?ticket=`: it validates the ticket and connects to go2rtc
  `/api/ws?src=<stream>` over the socket (WebRTC signalling, and MSE as fallback). It reads the messages: one `webrtc/offer` of a client that only receives and one
  `mse` go through; everything else ends the connection. The direction at each medium counts (`recvonly`), not the one for the whole session, where Firefox always writes `sendrecv`. An offer is read line by line in one strict way: `letter=text` up to CR LF or LF; one with any other control character, or a line of another form, is refused as a whole. The addresses of the client (`webrtc/candidate`, and those in the offer) are left out: go2rtc would send
  to each of them, whoever it belongs to, and the client calls first anyway. An error of go2rtc reaches the client as `video.codec.unsupported` or
  `video.source.failed`, never with its text. There is no WHEP endpoint: without a connection the node could not end the stream.
  Media itself flows by WebRTC (UDP 8555 / TCP 8555) directly between client and go2rtc.
- **The media port** answers only to a client that knows the ICE credentials of a running stream, which only the answer to its own offer holds; anybody else gets
  nothing, over UDP and TCP. After the end of the stream the same credentials get nothing either (VID-I-008).
- **A stream ends with its connection** to the node, whoever closes it. go2rtc goes on with WebRTC when the socket closes, so the node first sends a second
  offer of the same peer with ICE credentials that nobody has. If go2rtc still lists the viewer 45 s later (it takes about 30 s by
  itself to forget one), the gateway is started again: log 3303, and `video.forcedRestarts` in health.

- **Not tried** (T6.05): go2rtc on Windows and macOS (its interface is a Unix socket there too), a real camera, a real recorder, an export with a password in a real system. Two whole nodes
  with a go2rtc each: VID-I-019.

## 5. Video provider contract (T6.05)

Added to INT (`Features/Video/`), implemented by video connectors (C-RTSP, C-MILE…):

```csharp
public interface IVideoProvider
{
    ValueTask<Result<VideoCapabilities>> GetCapabilitiesAsync(DeviceHandle camera, CancellationToken ct);   // live, sub-stream, playback, ptz kinds, export formats, bookmarks, snapshot, audio, privacy masks
    ValueTask<Result<StreamSource>> GetLiveSourceAsync(DeviceHandle camera, StreamProfile profile /* Main | Sub | Auto */, CancellationToken ct);
    ValueTask<Result<StreamSource>> GetPlaybackSourceAsync(DeviceHandle camera, DateTimeOffset start, double speed, CancellationToken ct);
    ValueTask<Result<RecordingTimeline>> GetTimelineAsync(DeviceHandle camera, DateTimeOffset from, DateTimeOffset until, CancellationToken ct);
    ValueTask<Result> PtzAsync(DeviceHandle camera, PtzOperation operation, CancellationToken ct);
    ValueTask<Result<IReadOnlyList<PtzPreset>>> GetPresetsAsync(DeviceHandle camera, CancellationToken ct);
    ValueTask<Result<VideoSnapshot>> GetSnapshotAsync(DeviceHandle camera, DateTimeOffset? at, CancellationToken ct);
    ValueTask<Result<VideoExportHandle>> StartExportAsync(VideoExportRequest request, CancellationToken ct);
    ValueTask<Result<VideoExportStatus>> GetExportStatusAsync(VideoExportHandle handle, CancellationToken ct);
    ValueTask<Result<ReadOnlyMemory<byte>>> ReadExportAsync(VideoExportHandle handle, long offset, int count /* ≤ 1 MiB */, CancellationToken ct);
    ValueTask<Result> CreateBookmarkAsync(DeviceHandle camera, DateTimeOffset at, TimeSpan? duration, string text, CancellationToken ct);
}

public sealed record StreamSource(Uri Url /* rtsp, rtsps, http(s) */, StreamCredentials? Credentials /* never in the Url */,
    DateTimeOffset? ExpiresAt /* short-lived VMS tokens */, string? Codec /* h264 | h265 | mjpeg, if known */, bool Audio);
public abstract record PtzOperation
{
    public sealed record ContinuousMove(double Pan, double Tilt, double Zoom /* −1..1 */, TimeSpan Limit) : PtzOperation;
    public sealed record Stop : PtzOperation;
    public sealed record GotoPreset(string PresetId) : PtzOperation;
    public sealed record Home : PtzOperation;
    public sealed record ClickToCentre(double X, double Y /* 0..1 in the image */, double? ZoomFactor) : PtzOperation;
    public sealed record AreaZoom(double X, double Y, double Width, double Height) : PtzOperation;
    public sealed record Focus(double Speed) : PtzOperation;
    public sealed record Iris(double Speed) : PtzOperation;
}
public sealed record RecordingTimeline(IReadOnlyList<VideoRange> Recordings, IReadOnlyList<VideoRange> Motion, IReadOnlyList<VideoBookmark> Bookmarks);
```

- **Refusals** are the errors of `VideoProviderErrors`; the node shows any other error of a connector as `video.source.failed`, without its arguments. A
  password is in `StreamSource.Credentials` and in `VideoExportRequest.Password` only; the texts (`ToString`) of these records leave it out, and the path and
  query of the address too.
- **`ContinuousMove.Limit`** is a duty of the connector: the camera stands still after it without another operation, also when no node can tell it to. The connector
  gives the limit to the camera (time-out of an ONVIF continuous move); where the protocol has none, it stops the camera itself.
- **Sizes**: a picture has at most 5 MiB (`VideoSnapshot.MaxBytes`, as FIL `video.snapshot`), a part of an export 1 MiB. Whoever has the connector refuses a larger
  picture (`video.snapshot.too_large`), before it travels. Both fit into a message of the integration host (64 MiB). A picture can be larger than a NATS message
  (4 MB, HST §7.4): the node that runs the connection stores pictures and exports in FIL itself, and only calls without bytes go between nodes.
- **One encoding** (`VideoCalls`, in `Watchpoint.Integrations.Loading`): a call and its answer are JSON, with the bytes of a picture or of a part of an export
  beside it. Isolated and remote hosts carry it in the request `video` (IHO §5.2), and the nodes of a cluster between each other. A call names its camera by its
  key; whoever has the connector takes the device from the device map of the connection, so a device that is not there, or disabled, is `video.camera.no_provider`.
- **`IConnectionVideoChannel`** (IRT §7.1) runs a call on the connection of this node. A call has 15 s. After that it is refused, without a fault of the
  connection: one slow camera must not stop the others. A provider that throws is a fault as everywhere.

Standard type `video.camera` (added to SCM library by T6.05): capabilities `health`, `video`
(properties `recording` boolean, `streaming` enum available/failed/unknown; azimuth, field of view and range via REG
geometry), `ptz` (optional; commands `ptz.gotoPreset {preset}` (normal), `ptz.home`), `tamper` (optional), so that
CMD/automations can drive presets; continuous PTZ goes through §7, not CMD (latency).

In a cluster the node the client is connected to serves the stream: its go2rtc connects to the camera. It asks the node that runs the connection for the source
(IRT §7.7). While no node runs the connection the camera is `video.camera.offline`.

Stream addresses must be reachable **by the gateway of every node** (for remote hosts in M9, an edge gateway on the host).

## 6. Stream requests and tickets (T6.05)

```csharp
public interface IVideoService
{
    Task<Result<StreamTicket>> RequestLiveAsync(DeviceId camera, StreamProfile profile, VideoRequester requester, CancellationToken ct);
    Task<Result<StreamTicket>> RequestPlaybackAsync(DeviceId camera, DateTimeOffset start, double speed, VideoRequester requester, CancellationToken ct);
    Task<Result<RecordingTimeline>> GetTimelineAsync(DeviceId camera, DateTimeOffset from, DateTimeOffset to, VideoRequester requester, CancellationToken ct);
}
public sealed record StreamTicket(string Ticket /* 256-bit random, base64url */, DateTimeOffset ExpiresAt /* 30 s to connect */,
    string WsUrl, StreamInfo Info /* codec, profile, playback start */);
```

1. Rights (RGT): live → `video.live` on the camera; playback → `video.playback` with
   `MaxLookback` constraint (start ≥ now − lookback, else `video.playback.lookback_exceeded` with the earliest time allowed; the longest of several grants counts).
   It holds while the recording plays, with 1 min for the connection: one that plays slowly falls behind and ends (`rightLost`);
   client kind allowed. The mobile client has live video only in v1: playback, PTZ, exports and bookmarks are refused, whatever its grants say. A camera the person does not see (`operate.devices.view`) is not found; one they see and may not watch is refused.
2. Resolve the camera's connection → `IVideoProvider` (`video.camera.no_provider` otherwise),
   capability check.
3. **Reuse**: live streams are shared per (camera, profile); playback streams are per viewer. The connector is asked for the source at every request, so that a
   camera that was disabled or has another password is noticed. When the address is another one and nobody watches, the stream starts afresh in go2rtc, which may
   still be trying the old address for somebody who has left; who watches keeps the stream, and go2rtc goes on with the new address when the old one ends.
   A recording has a start and a speed (1, or one of the speeds of the camera, else `video.capability.unsupported`); another time or speed is another request. When its
   source ends before it does, the connector is asked for a new one from the time the recording will have got to. It is dropped 5 s after its viewer; one that nobody came for
   stays as long as its ticket is good. A client that comes when its stream is gone hears `gatewayLost`, and no record says that something was shown.
4. Get source (with credentials from the provider; credentials embedded in the go2rtc source URL
   only, never logged: every address in what go2rtc writes is cut to its kind), register with go2rtc
   if not registered; refresh sources that expire (`ExpiresAt` − 10 s) transparently.
5. Issue a **one-time ticket** bound to (user session, stream key, client IP), valid 30 s for the
   first connection; the proxy consumes it, also when it was not good. Only the node that gave it knows it (as a hash).
   **While a stream runs** the node asks every second for the session, the right and the camera, whatever node took them away: the stream then ends within 2 s of the
   moment this node knows (IDN §6.2, RGT §11.1), with close code 4000 and a reason: `sessionRevoked`, `sessionEnded`, `rightLost`, `cameraGone`, `gatewayLost`, `protocol`, `shutdown`,
   `unconfirmed`. `cameraGone`: the camera or its connection was removed or disabled, or the camera is no longer known to its system.
   `sessionEnded`: "revoked" (`ISessionRegistry.IsRevoked`) does not cover a session that is over by itself, so a stream has an end from the start: the
   longest time of the session, or `Identity:RefreshIdleLifetime` after the ticket, whichever comes first (IDN §6.3). A client that is still signed in
   then asks for a new ticket. The last one is of a node that cannot read who was signed out: a stream there ends when the access token it was asked for with is over
   (IDN §6.2), and live video belongs to the reads that go on until then.
6. Audit `video.liveViewed` (aggregated per user × camera × 10 min). A recording has two records: `video.playbackStarted` (`from`, `speed`) before the first picture, so that it is known
   also when the node dies, and `video.playbackViewed` (`from`, `to`, `speed`) when it ends, with the range that was seen. Without the first one there is no stream, as for live; when the
   second cannot be written, that is an error in the log (3316).
7. **Timeline**: at most 31 days for each request. What is older than the person may look back is left out, and the connector is not asked for it; when nothing is left it is
   `video.playback.lookback_exceeded`. Whatever the connector answers is cut to the range.

Limits: `Video:MaxStreamsPerUser` (default 32), `Video:MaxPlaybackSessions` (default 64 per
node); 429-like `video.limit.reached`, and `video.playback.limit_reached` for the node.

## 7. PTZ arbiter (T6.05)

**One lock for each camera of the site**, in memory on the node that runs the connection of the camera (`IPtzChannel`, IRT §7.8). A node that is asked for a camera of
another node checks the right (`video.ptz`, §6) and passes the operation on with who asks and their priority. Moves by hand and the commands `ptz.gotoPreset` and
`ptz.home` (CMD: people, automations, scripts, alarm actions) pass the same lock; there is no other way to move a camera.

- **Who has it.** Whoever moves the camera first has it until they have not moved it for `Video:PtzHoldTime` (default 30 s), or let go. Somebody with a **higher**
  priority takes it. An equal one does not: `video.ptz.locked { by, until }`. The same person does from another session.
- **Priority** 1–10. A person: `ptzPriority` of their grants of `video.ptz` for this camera, the highest of several, 5 without one (RGT §3). Who may only send commands
  to the camera counts as 1: they move it when nobody has it. Automations, scripts and alarm actions 8; an automation for the safety of life (`lifeSafety`) 10. A person
  gets 9 or 10 only on purpose, and only from somebody who has it (RGT §10).
- **A continuous move ends 1 s after the last word**, whoever fell silent: the client, its connection or its node. The clock runs on the node that has the lock; the stop
  is an operation of its own (log 1909 when the camera does not take it). The same limit goes to the connector (§5, `ContinuousMove.Limit`, INT-C-042), so the
  camera also stops when that node or its connection fails.
- **The connection moves to another node**: its locks and clocks are gone, the camera stops by the limit in the connector, and the next node starts without a holder and
  sends nothing until somebody asks. A question carries the lease of the connection (CLU §5); a node with another lease refuses.
- An operation that was overtaken on its way (each has a number for its source) is left out: a move that arrives after the stop does not start the camera again.
- **One operation**: `POST …/ptz` `{ action, … }`, `action` one of `move` (`pan`, `tilt`, `zoom`), `stop`, `preset` (`preset`), `home`, `centre` (`x`, `y`, `factor`), `area`
  (`x`, `y`, `width`, `height`), `focus`, `iris` (`speed`), `release` (let go). A `move` ends after 1 s.
- **To go on moving**: `POST …/ptz/ticket` gives a ticket (§6: once, 30 s, this session, this address, this node) for `GET /video/v1/ptz?ticket=`, a WebSocket for one
  camera. It is not good for watching, nor the other way round. The client sends the same objects; at most 10 moves a second reach the camera, of what comes faster the newest
  counts, and a stop takes the place of a move that waits. A message that is wrong ends the connection.
  - The node sends `{ type: "state", by, until, mine }` at the start and whenever that changes. It looks every second and at every operation, so whoever loses the camera
    knows within a second, also when they do nothing, and at once when they move it. What was refused is `{ type: "error", error }`.
  - The right is asked at every operation, the session, the right and the camera every second as for a stream (§6). **However the connection ends, what the client moves stops
    at once**; who lost the right also lets go.
  - A person has at most `Video:MaxStreamsPerUser` such connections, counted apart from the streams.
- While the node cannot read who was signed out, no camera is moved by a request (IDN §6.2); an open connection goes on until its access token is over.
- **Audit**, on the node with the lock: `video.ptzTaken` for each new holder (with who lost it) and `video.ptzRefused` once for each person who was refused while the
  same holder had the camera; not one for each move. When the audit cannot take the record (its queue is full and its file cannot be written), that is an error in the
  log (1910) and what was done stays done: the caller hears what became of the move.

## 8. Video UI (T6.06)

- **VideoPlayer** (T6.06a, `operation/src/video`): one camera on one `<video>`. For now in the tab *Video* of a device whose type has the capability `video`, for a
  person with `video.live`. A tab that is open stays when the right goes and says so.
  - **Connection**: WebRTC (`recvonly`) over the signalling of §4. When it shows no picture within 5 s, is refused or loses its way, MSE over the same connection, with the codecs the
    browser says it plays. Nothing playable is `video.codec.unsupported`. Every new try needs a new ticket. No sound is asked for yet.
  - **States**: `idle` (nobody sees it), `connecting`, `playing`, `waiting` (it asks again by itself), `ended` (only a person begins again, with a button). Each says why in plain words.
  - **Again by itself**, after 1, 2, 4 … 30 s (± 20 %; from 1 s again after 10 s of pictures): `sessionEnded`, `gatewayLost`, `shutdown`, `unconfirmed`, a connection that was cut, a
    node that does not answer, `video.camera.offline`, `video.camera.signin_refused`, `video.source.failed`, `video.gateway.unavailable`, `video.limit.reached`. **Not by itself**: `rightLost`, `sessionRevoked`,
    `cameraGone`, `protocol`, a refusal of the ticket, no codec.
  - **What is shown is live or not there**: the pictures are counted, "connected" says nothing. A picture that stands still for 5 s goes away and the player asks again.
  - It lets go of the stream as soon as nobody sees it (out of view, page hidden, tab closed, signed out) and empties the element: no picture stays. The ticket and its address are
    used once and are in no state, cache or log.
- **Video wall** (T6.06b): `/video` in the navigator for `video.live`, and `/video/{id}` for a layout of the person.
  - **Shapes** (`wall.ts`): 1, 2×2, 3×3, 4×4, 1+5, 1+7, or own columns and rows up to 6×5 = 30 tiles (`MaxStreamsPerUser` is 32). A camera behind the last tile of a smaller shape comes back
    with a larger one.
  - **Kept** in the preferences of the person at this workstation (`video.wall`, `video.layouts`: UIO §5), every change at once: there is no workspace on the server. Only ids of cameras and the
    names of the layouts. Each window can show another layout. When two windows change the same one, the last change stays.
  - **Cameras** are dragged from the navigator, the device list, the favourites, the global search and the alarms, and between tiles (they change places), or chosen from a list in the empty tile. A
    device without video brings the cameras linked to it (REG link `cameraViews`): the first into the tile, the others into the next free ones. Without one the wall says so.
  - **Stream**: tile area × zoom² < 640×360 → Sub, else Main; back to Sub only below 80 % of that, and a new size counts when it has stayed 0.5 s. The menu *Stream* of the tile overrules it. A
    camera without a sub stream (`capabilities.subStream`) has Main and no menu. A change is a new ticket: the picture is away for a moment.
  - **Full screen** of one tile (button, `f`). `f`, `p` and `Delete` held down act once. **Digital zoom** 1–8×: wheel, pinch, drag, `+` `-` `0` and arrows; the mini-map shows which part is seen.
  - **Toolbar** of the tile: stream, whole picture, full screen, remove, a picture, replay, PTZ; each only when camera and rights allow it. There is no audio yet.
  - Right to left the tiles begin at the right; the picture, the zoom and the mini-map are never mirrored.
- **16 tiles** (VID-U-060): the desktop plays 16 sub streams at once and keeps up with them; the test writes the pictures per second and the processor time into its report.
  The figure for real cameras belongs to a real machine (`Architecture/tests/real-machines.md`).
- **Locked screen** (UIO §4.2): every player ends when the screen locks and asks for a new ticket after it.
- **Linked video** (T6.06c, `video/LinkedVideo.tsx`): the details of an alarm (under its actions, which stay in place) and the panel of a device show the cameras that view the
  device (REG link `cameraViews`), or the device itself when it is one, for `video.live`. Live by themselves; four at once, the others after *Show all*; one that is scrolled out of view has no
  stream. The page of a camera has the tab *Video* and shows none beside it. It is an extension of the shell: `OperationExtension.deviceContext(deviceId, moment?)`.
  - **From 10 s before the alarm** (`raisedAt`, camera with recordings, `video.playback`), per camera, and back to live: `POST …/playback` with that start. The picture says the time of the
    recording in the time zone of the site; it is the time asked for plus how long there were pictures. After a cut a new ticket goes on from there, not from the beginning.
- **Playback** (T6.06d, for `video.playback` and a camera with recordings): in the tiles of the wall and in the tab *Video* of a camera. Nothing of it is kept: a wall that is opened
  again is live.
  - **Instant replay**: −30 s and −10 s, from now or from where the recording is. It is the way from live to a recording; *Back to live* is the way back.
  - **A moment, a speed or a break is a new request** (`POST …/playback { start, speed }`), with its ticket and its records in the audit (§6). So a jump on the time line is asked for when the line
    is let go: the pointer goes up, or no key was pressed for 0.6 s; Escape forgets it.
  - **Bar** under the picture, on the wall for the tile that was used last: play and pause, −30 s, −10 s, speed (1 and `playbackSpeeds` of the camera; in step only what all of them can), go to a
    time (in the zone of the site, to the minute), back to live. There is no step by single pictures: no connector offers one (`VideoCapabilities`).
  - **Pause** ends the stream, so nobody watches on at the node. The last picture stays on a canvas in the tile until it plays on, the screen locks or the tile closes.
    No stream tells that the right to it went. So the time line of its moment is asked for, at the pause and after each change of the rights: refused, the picture goes and the reason is
    shown. A node that does not answer says nothing about the right: the picture stays.
  - **Time line** from 1 min to 7 days (nine levels: buttons, wheel, `+` `-`) with recordings, motion and bookmarks; a bookmark is a button that goes there. It is asked for in fixed parts, so
    that the same time is not asked for twice: the part of now is good for 30 s, the others for 5 min. It runs after the recording unless the person looks elsewhere (earlier, later). Its
    scale has the hours and days of the site. Time goes from left to right in every language. Why there is nothing is said: nothing recorded, or the reason of the service.
  - **In step**: a box when two tiles or more play recordings. What one does, all do, each with a request of its own. One clock, set by the first that has a picture: a tile that is more than 1 s
    from it (at a higher speed: more than what plays in 1 s) is asked for again, from where the clock will be when its first picture comes (the time its last one took). Not again
    before 10 s, then 20, 40, 80 s: a camera that cannot keep up does not fill the audit.
  - What a camera has no recording of is said in its tile (`video.recording.none`); the others go on.

## 9. PTZ controls and joystick (T6.06e)

In the live tiles of the wall and in the tab *Video* of a camera (there without a joystick), for `video.ptz` and a camera that can move (`capabilities.ptz`); each control only when the camera can do it. Not over a recording.

- **Moving the camera** begins with the button of the tile, the key `p` or the joystick, and ends with them, with Escape, and when nobody sees the tile. One tile of a window at a
  time. While it is on, the tile has a connection of its own to the camera (§7) and shows the whole picture: the digital zoom rests, and its keys and the pointer move the camera.
  - **Buttons** for the four directions and a slider for the zoom that springs back: they move as long as they are held, with half the speed, with Shift all of it.
  - **In the picture**: a click is its new middle, a rectangle (from 2 % of the width and height) its new part. The black beside the picture is no place in it.
  - **Home** and **Positions**, the first nine with their digit.
  - **Keys** of the tile: arrows (Shift: fast), `+` `-`, digits 1–9 for the positions. When the tile or the window loses the keys, the camera stops.
  - Left is left in every language.
- **What is held is said again** every 0.4 s, as the camera stops 1 s after the last word, and a change after 0.1 s at the earliest. After a refusal or a cut it does not go on by itself: the
  hand has to let go first; a new press of a button or of the slider counts as that.
- **Who has the camera** is written in the tile: "Controlled by S. Benali, 12 s", by the clock of the node. A refusal says who. Whoever ends moving lets go of the camera.
- **A connection that ends** comes back by itself after 1, 2, 4 … 30 s for the same reasons as a stream (§8); without the right only with a button.
- **Joystick** (Gamepad API, desktop and Chromium-based browsers) for the **tile that was used last**, which has a frame while a joystick is there. Read 20 times a second, only in the window the
  person works in and while the wall is seen.
  - An axis has a dead zone of 0.1 and grows from its edge. It counts from when it was in its middle once: a throttle that rests at its end moves nothing. A stick that is held while the
    tile changes moves the new camera only after it was in its middle.
  - Buttons 1–9 go to the positions, button 10 to the next camera of the wall, button 11 takes a picture of the tile (§10).
  - The panel *Joystick* of the wall chooses the axes (pan, tilt, zoom), their direction and the buttons for the next camera and for a picture, and shows what the stick says; cameras stand still
    meanwhile. Kept in the preferences of the person at this workstation (`video.joystick`).
- Focus and iris have no control yet: §7 takes them, no connector offers them.

## 10. Snapshots, exports, bookmarks

**Pictures** (`IVideoPictureService`)
- `POST …/snapshot` stores the picture of now and needs `video.live`; `POST …/playback/snapshot { at }` one of the recording and needs `video.playback` with the look back.
- The picture comes from the provider. The node that runs the connection stores it (`IVideoPictures`, IRT §7.7): pictures do not travel between nodes.
- **A camera whose provider gives none** has a picture of its live stream (`Frames`): go2rtc takes the next whole picture and gives it to FFmpeg through a pipe, with arguments of its own. It is made
  and stored by the node that was asked, which has the stream. One at a time for each camera (who asks meanwhile gets the same), 4 on a node, 10 s, 5 MiB. Without FFmpeg or go2rtc it stays
  `video.capability.unsupported`, and so do pictures of a recording; `snapshot` of the capabilities is true when this node can make one.
- FIL category `video.snapshot` (jpeg, png, 5 MiB, sensitive) with the camera, the time and whether it is from a recording. A picture that a person takes is kept for
  `Video:SnapshotRetention` (90 days). At most 10 of a person from one camera in a minute (`video.snapshot.limit_reached`).
- **Who opens it** needs the right **now**: `video.live` for one that was taken live, `video.playback` with the look back for one from a recording. That an alarm is visible does not
  open its picture. Nobody uploads or deletes them.
- Audit `video.snapshotTaken` (file, time), written as soon as the picture is stored: whoever leaves meanwhile does not end that. FIL audits the download.

**Bookmarks**: `POST …/bookmarks { at, text, duration? }` needs `video.playback` with the look back; 1 to 500 characters, 2 h at most, not in the future. Audit `video.bookmarkCreated`.

**Alarm actions** `Snapshot` and `Bookmark` (ALM §14): with the rights of the identity of the alarm actions, on every camera named or linked. The picture refers to the alarm and goes with it
(ALM §7.5); it has no retention of its own and does not count for the limit. The clock behind the time of an alarm can be ahead: its bookmark is never later than now. A recorder
writes a little later than now: when it says that it has no recording of an alarm less than 10 s old, it is asked again every 2 s until then.

**Automations** (AUT §7.9) take pictures and set bookmarks with the rights of their identity. Theirs count for the limit and are in the audit with the run (`run`), also those of an alarm; the bookmark
waits for the recorder in the same way.

**Exports**: the recordings of 1 to 16 cameras of one system in one file, made in the background.
- **Rights**: `video.export`, and `video.playback` with the look back, for every camera. The grant of `video.export` can ask for a reason, a step-up proof and a second person (RGT §5); they are taken together
  over the cameras, and the proof is used up last. Refused at once: a range longer than `Video:MaxExportDuration`, a format or a password the system cannot do, cameras of several systems.
- **The second person** (`awaitingApproval`): never who asked; they have `commands.approve`, `video.export` and the look back for every camera. For everybody else the request is not there. They see
  the export with its cameras, range and reason and approve it, or refuse it with a reason. The first decision counts; when the export ended meanwhile the
  answer is `not_pending`. Without a decision, or when the node died before it took effect (nobody can decide again then, and it names no second person), within `Video:ExportApprovalWindow` (4 h) it ends as
  `video.export.approval.expired`. Until the system begins, the rights of both are asked in every round. Whether there is a password they see, not which.
- **Where**: a row of `wp_video.exports`. The node that runs the connection makes it (`ExportWorker`, a round every 2 s), one at a time for each connection; when the connection moves or the node
  stops, the next node goes on with what the system has begun. The system is asked **once**: a start that nobody confirmed within 1 min is `video.export.interrupted`.
- **Without an owner**: a connection that is stopped, disabled or deleted belongs to no node. What needs no system is therefore done by every node, and the first one counts: an export ends when its right is
  lost, it is too old or its start was lost, and the password of an ended one is deleted. In a cluster a lost right ends it after 10 s, because a node may not have read a new grant yet; until then it
  does not begin, and a file is never handed out without the right.
- **How many**: `Video:MaxExportsPerUser` (2) of a person run on the whole site, more of them wait; 20 that did not end is the most. One that does not end within 24 h fails.
- **A right that goes ends it**: the rights are asked in every round, waiting or running, and once more when the file is there. The look back counts from the time of the request, so an export does not
  grow too old while it is made; a look back that is shortened counts.
- **The file** is fetched in parts by that node (never through another one) into FIL `video.export` (mp4, zip, 4 GB, 30 days, sensitive). A file shorter or longer than the system said is not kept;
  it is fetched at most 5 times.
- **Who opens it** has all these rights **now**; for the person who asked, the look back counts from when they asked. Nobody uploads or deletes one.
- **Evidence**: the SHA-256 of the file is in the row, which stays when the file is gone, in the audit and in every answer.
- **The password** goes from the request into the vault (SEC §6) and from there to the system; then it is deleted, also when the export ends before or is refused. One that a stopped node left without its export is deleted when a node starts. The row, the audit and the answers say that there is
  one. An export whose password is lost before it could be used fails.
- Audit `video.exportRequested` (cameras, range, format, reason) before the row is there, `video.exportReady` (file, size, SHA-256) before the file is handed out: without the record there is no export.
  `video.exportApproved` and `video.exportRejected` have the second person as actor and name who asked; every later record names the second person (`decidedBy`). A decision that cannot be recorded
  did not happen. `video.exportFailed` and `video.exportCancelled` say how it ended otherwise; FIL audits the download.
- A person sees and ends only their own, and sees those they may decide about. The live topic `videoExports` has both (of their own the last 50) and every change, from whichever node.

**In the client** (T6.06f, `operation/src/video`); each only when the camera and the rights allow it:
- **A picture**: in a tile, in the tab *Video* of a camera, with a button of the joystick, and in the bar of a recording (then of the moment that is shown). It is stored first and then shown, with a
  button to save it. The page lets go of it when the dialog closes and when the screen locks.
- **A bookmark**: in the bar of a recording, for the moment that is shown, with a text; no duration yet. The time line has it at once.
- **An export**: in the bar, of the camera, or of all tiles that play in step. The range begins a minute before what is shown, in whole minutes. There is a password, typed twice, when the system of every
  camera can use one. The reason, the proof and the second person are asked for when the service says so: the client does not know the grant.
- **Page** `/video/exports` for `video.export`: those that wait for a decision of the person, then the last 50 of their own, with the progress from the live topic, the SHA-256, save, cancel, approve and
  refuse. The browser or the shell writes the file to the disk by itself, with a ticket (FIL §6.6), and goes on after a cut.

## 11. API

| Method and path | Permission | Description |
|---|---|---|
| `POST /api/v1/video/cameras/{id}/live` `{ profile }` | `video.live` | → ticket |
| `POST /api/v1/video/cameras/{id}/playback` `{ start, speed }` | `video.playback` | → ticket |
| `GET /api/v1/video/cameras/{id}/timeline?from=&to=` | `video.playback` | `{ recordings, motion, bookmarks }` |
| `GET /api/v1/video/cameras/{id}/capabilities` | `video.live` | |
| `POST /api/v1/video/cameras/{id}/ptz` | `video.ptz` | One operation (§7) |
| `POST /api/v1/video/cameras/{id}/ptz/ticket` | `video.ptz` | → ticket for `GET /video/v1/ptz` |
| `GET /api/v1/video/cameras/{id}/presets` | `video.ptz` | Saved positions `{ items: [{ id, name }] }` |
| `POST /api/v1/video/cameras/{id}/snapshot` | `video.live` | → file (§10); its content at `/api/v1/files/{id}` |
| `POST /api/v1/video/cameras/{id}/playback/snapshot` `{ at }` | `video.playback` | → file |
| `POST /api/v1/video/exports` `{ cameras, from, to, format, password?, reason?, stepUpToken? }` | `video.export` | 202 → export (§10) |
| `GET /api/v1/video/exports`, `GET …/{id}` | `video.export` | Those of the caller, newest first, paged |
| `GET /api/v1/video/exports/approvals` | `video.export` | Those that wait for the caller (§10) |
| `POST /api/v1/video/exports/{id}/approve`, `…/reject` `{ reason }` | `video.export` | The second person decides |
| `DELETE /api/v1/video/exports/{id}` | `video.export` | Ends one that did not end |
| `POST /api/v1/video/cameras/{id}/bookmarks` `{ at, text, duration? }` | `video.playback` | |
| `GET /video/v1/ws` | ticket | Proxied media signalling |
| `GET /video/v1/ptz` | ticket | Moving one camera (§7) |
| `GET /api/v1/video/gateways` | `admin.health.view` | Gateway status |

## 12. Settings, errors, observability

| Key | Default |
|---|---|
| `Video:WebRtcPort` / `WebRtcCandidates` | 8555 / auto |
| `Video:StreamIdleTimeout` | 60 s |
| `Video:MaxStreamsPerUser` / `MaxPlaybackSessions` | 32 / 64 |
| `Video:PtzHoldTime` | 30 s |
| `Video:SnapshotRetention` | 90 days |
| `Video:MaxExportDuration` | 2 h (1 min to 1 day) |
| `Video:MaxExportsPerUser` | 2 |
| `Video:ExportApprovalWindow` | 4 h (1 min to 12 h) |

Errors: `video.camera.no_provider`, `video.camera.offline`, `video.camera.signin_refused` (argument `minutes` to the next try), `video.capability.unsupported`,
`video.recording.none`, `video.preset.not_found`, `video.snapshot.too_large`, `video.snapshot.limit_reached`, `video.playback.lookback_exceeded`, `video.playback.limit_reached`, `video.ticket.invalid`, `video.ticket.expired`,
`video.ptz.locked`, `video.limit.reached`, `video.gateway.unavailable`, `video.source.failed`, `video.codec.unsupported`,
`video.export.failed`, `video.export.right_lost`, `video.export.interrupted`,
`video.export.limit_reached`, `video.export.not_found`, `video.export.several_systems`, `video.export.too_long`, `video.export.rejected`,
`video.export.approval.expired`, `video.export.approval.not_pending`, `video.export.approval.self_forbidden`, `video.export.approval.right_lost`.

| EventId | Level | Message |
|---|---|---|
| 3300 | Information | Media gateway {Version} answers (WebRTC port {Port}) |
| 3301 | Error | Media gateway does not answer: {Reason} |
| 3302 | Information | No media gateway: {Path} is not there; this node shows no video |
| 3303 | Error | Media gateway is started again: {Viewers} viewers did not end within {Seconds} s |
| 3310 | Debug | Stream of camera {Camera} registered ({Profile}) |
| 3311 | Warning | Stream source for {Camera} failed: {Error} |
| 3312 | Information | Stream of camera {Camera} for {User} ended: {Reason} |
| 3313 | Warning | Streams could not be tidied: {Error} |
| 3314 | Warning | The media gateway did not confirm the end of a stream of camera {Camera}; it is watched |
| 3315 | Error | The watch over the media gateway failed and goes on: {Error} |
| 3316 | Error | What {User} saw of the recording of camera {Camera}, {From} to {To}, is not in the audit trail: {Error} |
| 3330 | Information | Export {ExportId} of {Cameras} cameras ready ({Bytes} bytes) |
| 3331 | Warning | Export {ExportId} ended without a file: {Error} |
| 3332 | Error | The exports could not be worked on; trying again |

Metrics: `watchpoint.video.streams` (gauge live/playback), `watchpoint.video.viewers` (gauge),
`watchpoint.video.tickets` (counter outcome), `watchpoint.video.ptz.commands` (counter).

## 13. Security

- go2rtc's interface is a Unix socket only the service's user reaches, behind a password; no RTSP listener; only the WebRTC port is exposed; the proxy validates
  tickets (one-time, short-lived, bound to session and IP) and enforces session revocation.
- Camera credentials only travel from the provider to go2rtc over its socket, and between the nodes of a cluster sealed with a key only the nodes have (SEC §6.5); addresses of streams are in no log,
  error, answer, audit record or file. A ticket is in no log either, also at `Debug`: the path is logged, never the query (API §10).
- Bundled FFmpeg is an LGPL build (no GPL components) — licence check in CI (DEP).

## 14. Tests

| Id | Test |
|---|---|
| VID-U-001 | go2rtc config generation (loopback API/RTSP, WebRTC port, candidates, ffmpeg path) |
| VID-U-002 | Supervisor health checks and restarts (fake process) |
| VID-U-003 | Stream registration/removal via API client (fake go2rtc) |
| VID-U-004 | Idle timeout removes streams after last viewer |
| VID-U-005 | Live stream reuse per camera/profile; playback per viewer |
| VID-U-006 | Source expiry refresh before ExpiresAt |
| VID-U-007 | Rights: live, playback lookback, client kind |
| VID-U-008 | No provider / capability unsupported / camera offline errors |
| VID-U-009 | Ticket: random, one-time, 30 s, bound to session and IP |
| VID-U-010 | Proxy validates ticket and forwards to loopback; rejects reuse |
| VID-U-011 | Session revocation closes proxied WebSocket |
| VID-U-012 | Credential redaction in logs |
| VID-U-013 | Limits per user and per node |
| VID-U-014 | Audit aggregation for live views; playback ranges audited |
| VID-U-015 | Timeline retrieval, cut to the range |
| VID-U-016…020 | PTZ arbiter: first holder, priority override, equal priority, hold time, dead-man stop |
| VID-U-021 | PTZ WebSocket throttling 10/s: tested as VID-U-088 |
| VID-U-022 | Preset/home via CMD respect the lock with automation priority: tested as CMD-U-127, CMD-U-128 and VID-U-083 |
| VID-U-023 | Snapshot via provider or frame fallback; FIL storage and references |
| VID-U-024 | ALM Snapshot and Bookmark actions: tested as ALM-U-259, ALM-U-260 and X-ALM-VID-C-001 |
| VID-U-025 | Export job lifecycle, max duration, FIL streaming, notification, audit |
| VID-U-026 | Bookmark creation |
| VID-U-027 | `video.camera` type and capabilities validate in the library |
| VID-U-028 | IVideoProvider bridged through IHO (isolated host) |
| VID-U-029 | Gateways API |
| VID-U-030…035 | Error translations (030: tested for every module as API-I-014); permission matrix per endpoint; capabilities endpoint; several gateways (033: comes with the edge gateways, until then a node lists its own: VID-U-029); stream names are never the same twice and none says of which camera it is; restart of go2rtc re-registers active streams |
| VID-U-036 | Player WebRTC connect flow (mock signalling) and status overlays |
| VID-U-037 | Fallback to MSE after 5 s failure |
| VID-U-038 | Auto-reconnect with backoff; stop when hidden |
| VID-U-039 | Stream profile selection with hysteresis; manual override |
| VID-U-040 | Layouts and custom layout saved in the preferences of the person |
| VID-U-041 | Drag cameras into tiles from tree/search/alarms |
| VID-U-042 | Full screen and digital zoom with mini-map |
| VID-U-043 | Tile toolbar actions gated by capabilities and rights |
| VID-U-044 | Linked video in alarm details and device panel |
| VID-U-045 | Play from alarm time − 10 s |
| VID-U-046 | Timeline zoom levels and marks rendering |
| VID-U-047 | Playback controls (speed, go to time) |
| VID-U-048 | Sync group drift correction |
| VID-U-049 | Instant replay |
| VID-U-050 | PTZ overlay continuous moves and stop on release |
| VID-U-051 | Click-to-centre and area zoom |
| VID-U-052 | Presets menu and home |
| VID-U-053 | Lock indicator and refusal message |
| VID-U-054 | Joystick mapping, dead zone, throttling, focused tile |
| VID-U-055 | Keyboard PTZ |
| VID-U-056 | Snapshot/export/bookmark dialogs |
| VID-U-057 | RTL layout of tiles and controls |
| VID-U-058 | Accessibility (labels, focus) |
| VID-U-059 | Mobile client kind: live only |
| VID-U-060 | Performance: 16 tiles live in desktop (Electron) with sub-streams — CPU budget (benchmark) |
| VID-I-001 | go2rtc real binary + RTSP test server (`mediamtx` container, MIT) → WebRTC in headless Chromium (Playwright) shows frames |
| VID-I-002 | H.265 source: WebRTC or MSE fallback per platform matrix: with the [trial on real machines](../tests/real-machines.md); what the player does without a codec is VID-U-037 |
| VID-I-003 | Ticket replay and expiry through real proxy |
| VID-I-004 | Gateway crash: streams re-registered, players reconnect |
| VID-I-005 | PTZ against an ONVIF PTZ simulator (C-RTSP test fixtures): with that connector (T6.07): tested as RTSP-I-002 |
| VID-I-006 | 50 concurrent viewers of one camera share one source connection |

## 15. Tasks

| Task | Sections | Tests |
|---|---|---|
| T6.05 | §4–§7, §10–§13 | VID-U-001…VID-U-035, VID-I-001, 003, 004, 006 and [its own rows](tests/VID-video/T6.05.md) |
| T6.06 | §8–§9 | VID-U-036…VID-U-060, VID-I-002 |
