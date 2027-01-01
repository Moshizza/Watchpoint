# C-RTSP — Generic RTSP / ONVIF Camera Connector

| | |
|---|---|
| Spec id | C-RTSP |
| Projects | `src/integrations/Watchpoint.Integration.Cameras` (package), tests `tests/integrations/Watchpoint.Integration.Cameras.Tests` |
| Package id | `watchpoint.integration.cameras` (builtin, licence class `standard`) |
| Milestone | M6 |
| Tasks | T6.07 |
| Event id range | 5500–5599 |
| Reference | ONVIF Core, Media (ver10), Media2 (ver20), PTZ, Events and Device specifications; WS-Discovery 1.0 (OASIS); RFC 2326 / 7826 (RTSP) — all public |

## 1. Purpose and scope

Bring IP cameras that are **not behind a VMS** into Watchpoint for live video, snapshots, PTZ
and simple camera events:

- **ONVIF mode**: WS-Discovery on the local network, device information, media profiles and
  stream URIs (Profile S, Media2/Profile T when available), snapshot URI, PTZ (continuous move,
  presets, home), events by PullPoint subscription (motion, tamper, digital inputs).
- **Plain RTSP mode**: cameras declared manually with RTSP URLs (main and sub stream), health by
  RTSP probing.

Implements `IVideoProvider` (VID §5) for **live** and snapshots; playback/export are not
provided (cameras' SD-card recordings — ONVIF Profile G — are a later extension).

## 2. Dependencies

Abstractions, SDK (ConnectorBase, PollingLoop, ISecureHttp). ONVIF SOAP client implemented in
the package (`System.Xml`, no WCF): request templates, WS-Security UsernameToken with
PasswordDigest, HTTP digest fallback. No third-party ONVIF library. Tests: `OnvifTestDevice`
(Kestrel SOAP responder in the test project emulating a camera, including WS-Discovery responder
and PullPoint events) and `mediamtx` container (MIT) as RTSP source.

## 3. Layout

Log event ids: 5500–5599 ([README §8](../README.md#8-observability-conventions)).

```
Watchpoint.Integration.Cameras/
├── manifest.json, settings/cameras.settings.json
├── types/cameras.server.json (connection root; cameras use the standard `video.camera` type)
├── i18n/, docs/
└── src/
    ├── CamerasConnector.cs (ICommandExecutor for ptz.gotoPreset/home, IVideoProvider, IDiagnostics)
    ├── CameraException.cs (why a request failed: the only text of an error)
    ├── Auth/CameraCredentials.cs, DigestChallenge.cs (RFC 7616), Authenticator.cs, AccessGuard.cs (§5.6)
    ├── Onvif/OnvifClient.cs (SOAP 1.2, pictures), SafeXml.cs, WsSecurity.cs, CameraAddress.cs, DeviceService.cs, MediaService.cs, PtzService.cs, EventsService.cs (PullPoint)
    ├── Discovery/WsDiscoveryProbe.cs (UDP multicast 239.255.255.250:3702)
    ├── Rtsp/RtspProbe.cs (OPTIONS/DESCRIBE with digest auth, SDP codec parsing), StreamTrust.cs (§5.6)
    ├── CameraSettings.cs (§4), KnownCameras.cs (what is known of the cameras, over a restart)
    ├── CameraVideo.cs (§5.4), CameraEvents.cs (§5.2)
    ├── CameraSession.cs (the supervision of one camera: rounds, state, streams; `CameraProblems`)
    └── CamerasLog.cs (log events and message keys), CamerasDiagnostics.cs
```

## 4. Settings (`settings/cameras.settings.json`)

| Field | Type | Default | Rules |
|---|---|---|---|
| `cameras` | array (≤ 2,000) | [] | |
| `cameras[].id` | string `^[A-Za-z0-9._-]{1,64}$` | required | native id |
| `cameras[].name` | string | id | |
| `cameras[].mode` | `onvif`, `rtsp` | `onvif` | |
| `cameras[].address`, `port`, `https` | host name or IP address, port, boolean | –, 80 or 443, false | device service `http(s)://<address>:<port>/onvif/device_service`; required for `onvif` unless `deviceServiceUrl` is given |
| `cameras[].deviceServiceUrl` | URL | null | for a device service in another place |
| `cameras[].pinSha256` | string | null | public key the certificate must have, for `https` and `rtsps` (SHA-256 of the SubjectPublicKeyInfo, K §9.4) |
| `cameras[].credentials` | credential set id | `default` | must be one of `credentialSets` |
| `cameras[].allowBasic` | boolean | false | §5.6 |
| `cameras[].mainUrl` / `subUrl` | `rtsp` or `rtsps` URL | main required for `rtsp` | `onvif`: instead of what the camera reports |
| `cameras[].profileMain` / `profileSub` | ONVIF profile token | chosen (§5.2) | |
| `cameras[].ptz` | `auto`, `off` | `auto` | |
| `cameras[].events` | boolean | false | §5.2; only `onvif`. Off, since each one keeps a connection open |
| `credentialSets` | array (≤ 200) | `[{ id: "default" }]` | secrets `user:<id>` and `password:<id>` (secret patterns, SCM manifest); both may be missing for a camera without users |
| `allowInsecureHttp` | boolean | false | needed for every device service with `http` (IRT §8) |
| `customCaPem` | PEM certificates | null | authorities for the cameras with `https` or `rtsps` and without a pin; null: those of the system |
| `healthInterval` | duration, PT10S to PT1H | PT1M | between two rounds of a camera |
| `requestTimeout` | duration, PT1S to PT30S | PT5S | for one request with its answer |
| `maxConcurrency` | 2 to 128 | 64 | requests at the same time (IRT §8) |

A URL holds no user, no password, no fragment and none of `{ } \`. Where a camera looks is set in the registry (geometry of the device), not here.

| Error code | When |
|---|---|
| `cameras.settings.credentials_unknown` | `credentials` names no credential set |
| `cameras.settings.http_not_allowed` | `http` without `allowInsecureHttp`; argument `camera` |
| `cameras.settings.address_invalid` | `address` is no host name and no IP address |
| `cameras.settings.url_invalid` | no complete URL with an allowed scheme; the value is not repeated |
| `cameras.settings.url_credentials` | a user or a password in a URL; the value is not repeated |
| `cameras.settings.pin_invalid`, `cameras.settings.ca_invalid` | no SHA-256, no certificate |

## 5. Behaviour

### 5.1 Inventory

Server `cameras.server` (native id `cameras`) → one `video.camera` device per configured camera: native id `id`, vendor name `name`, attributes `address`,
`manufacturer`, `model`, `firmware`, `serial` (GetDeviceInformation) and `codec`. Texts of a camera are cut to 64 bytes and one line.

- `ptz` is an unsupported capability until the camera has a PTZ service and a profile with a PTZ configuration, and always with `ptz: off` or `mode: rtsp`.
  `tamper` is one until the camera has sent a message about it, and always without `events`.
- What is known is kept in the store of the connection (64 keys `cameras.NN`, below the limits of INT §7.3 for 2,000 cameras), so the inventory is whole after a
  restart before the first camera answers. Changes are gathered for 2 s and reported together.

### 5.2 Supervision of a camera

Each camera has rounds of its own, one after the other (`CameraSession`). Connecting waits for none of them. The first rounds are spread over 1 min, or `healthInterval`
when that is shorter: little would be known for long otherwise. From the second one on they are spread over the whole interval, also after a restart of the node. A round:

1. **Is it there?** `GetSystemDateAndTime`, without a user. Any answer counts. It gives the clock offset for the `Created` of WS-Security; more than 10 s is the fault
   `clockDrift`, until it is less than 8 s.
2. **What does it have?** When that is not known, older than 24 h, or the camera was offline: `GetServices` (fallback `GetCapabilities`; used at the configured address, §5.7),
   `GetDeviceInformation`, then Media2 `GetProfiles` (fallback Media ver10), `GetStreamUri` and `GetSnapshotUri`. Main is the largest and sub the smallest picture in H.264 or
   H.265, in other codecs only when there is nothing else.
3. **Does the stream work?** RTSP `DESCRIBE` of the main stream every 10 min, in every round after a failure; of the sub stream too when it is on another server (§5.6). When it fails, the streams are asked for again, at most every 10 min.

**No answer** (no connection, no TLS, time limit): again after 10 s; after three times the camera is offline and asked after 1, 2, 4 and then every 5 min (from `healthInterval`
on, if that is longer). **One camera does not hold up another**: requests in the background to cameras that did not answer last time use at most half of `maxConcurrency`. A device that is
switched off is not contacted (INT §7.2).

| State | Fault | Reason |
|---|---|---|
| online | –, `clockDrift` | |
| degraded | `configError` | `passwordRefused`, `passwordInClear`, `certificateNotTrusted` (RTSP), `profileMissing`, `noStream` |
| degraded | `commFail` | `onvifFailed`, `streamFailed`, `eventsFailed` |
| offline | | `unreachable`, `certificateNotTrusted` |

With `passwordRefused` and `passwordInClear` the reported reason has the time of the next try: `passwordRefused (next try 14:05 UTC)`.

`video.streaming`: `available` after a description of the main stream, `failed` when there is none or the camera is offline. Every reason has a text that says what to do
(`messages.problem.<reason>`). An import and `health.refresh` run a round at once.

**Events** (`CameraEvents`, for cameras with `events`): one subscription (`CreatePullPointSubscription`) and one `PullMessages` after the other, which the camera answers when
something happens, after 20 s at the latest. Each such camera has one open connection; these requests wait outside the gate, or they would hold all its places. The others
of the subscription go through it. The address of the subscription is used like every other one, its reference parameters go back in each header (at most 8, 2,048 characters).

- **When**: the camera is imported and switched on, not offline, and does not refuse the password. Otherwise there is no subscription.
- **Term** 5 min, renewed when 80 % are nearly over. A camera that cannot renew gets a new subscription, and the old one is ended. When the connection stops, every subscription is
  ended, within 5 s for all together; what is left behind ends by its term.
- **After a failure** again after 10, 20, 40 s … 5 min. After the second one in a row the camera is `degraded` with `eventsFailed`, until an answer comes.
- **Pace**: at most one request in a second, and one in 5 s to a camera that says at once that there is nothing.
- **An event is a change** of a topic and its source (all of `Source`). For people the source is the item `Rule`, the name of the motion area, else the first one; the titles of the
  events name it. What is said again is none. Exception: an active state that is said again after 1 min or more, since
  some cameras never say that a motion has ended. A state at the beginning of a subscription counts when it is active or differs from the known one.
- **Time**: the one of the camera, corrected by the difference of the clocks; none when that is 5 min or more from now.
- At most 64 topics and 64 states for each camera are kept in mind, and 100 messages are taken from one answer.

| Topic (prefixes do not count) | Active | Ended |
|---|---|---|
| `VideoSource/MotionAlarm`, `RuleEngine/CellMotionDetector/Motion`, `RuleEngine/MotionRegionDetector/Motion` | `video.motion` `{source}` | `video.motionEnded` `{source}` |
| `Device/Trigger/DigitalInput` | `video.inputActivated` `{input}` | `video.inputRestored` `{input}` |
| `VideoSource/GlobalSceneChange/*`, `RuleEngine/TamperDetector/*`, `Device/Tamper*` | `tamper.tamper`, and `tamper.tampered` while one source is active | `tamper.tamperRestored` |
| others | counted for the diagnostics | |

Authentication: §5.6.

### 5.3 Plain RTSP mode

The same rounds (§5.2) with RTSP `OPTIONS` instead of step 1 and without step 2. No PTZ, no events, snapshot via
gateway frame grab (VID §10 fallback).

### 5.4 Video, PTZ and commands

`IVideoProvider` (VID §5). Playback, export and bookmarks are not supported: there is no recorder.

| Method | Implementation |
|---|---|
| `GetCapabilitiesAsync` | What the last round found (§5.2); before the first answer only live. Sound as the profile or the description of the stream says |
| `GetLiveSourceAsync` | The address of the stream from §5.2, user and password beside it, never in it. A camera that is not known yet, or did not answer last time, is asked first. **No source while the stream refuses the password or wants it in clear without `allowBasic`**, nor before it is known how it wants to see it: the gateway would send it, again and again (§5.6) |
| `GetSnapshotAsync` | HTTP GET of the address of the picture, at most `VideoSnapshot.MaxBytes`; JPEG or PNG by its first bytes, whatever the camera calls it. Without an address the node takes a picture from the stream (VID §10) |
| `GetPresetsAsync` | `GetPresets`, asked each time; at most 256, tokens of at most 64 characters |
| `PtzAsync` | Below; before everything that §5.2 asks (`CommandPriority.High`) |

**PTZ** uses the main profile, or the first one with a PTZ configuration. What the camera can do is what its PTZ node says (`GetNodes`); without an answer, moves and presets.

| Operation | ONVIF | Offered with |
|---|---|---|
| `ContinuousMove` | `ContinuousMove` with the speed of every axis the node has, also 0: an axis that is not named goes on. `Timeout` is `Limit` | a continuous space |
| `Stop` | `Stop` | always |
| `GotoPreset`, `Home` | `GotoPreset`, `GotoHomePosition` | `MaximumNumberOfPresets` not 0; `HomeSupported` |
| `ClickToCentre` | `RelativeMove` in `PanTiltSpaces/TranslationSpaceFov`: the middle is (0, 0), the upper right corner (1, 1). Closer by the factor only with the space of the next row | that space |
| `AreaZoom` | the same to the middle of the area, and in `ZoomSpaces/TranslationSpaceFov` 1 / the longer side | both spaces |

- Both spaces are in the ONVIF PTZ Service Specification, annex "Additional PTZ Spaces", section "Relative Translation Spaces" (read in version 26.12). The value of the zoom is the width
  of the picture divided by the width of the wanted part: more than 1 is closer.
- Without these spaces there is no click to centre: the other spaces say nothing about the picture, and a guess would turn the camera elsewhere.
- **A camera that does not take the `Timeout`** (`TimeoutNotSupported`) is moved without one. Then the connector says stop after `Limit`, and when the connection ends.
  A move that the camera did not carry out changes nothing about the end of the one before.
- Focus and iris are not supported.

Commands: `ptz.gotoPreset` and `ptz.home` are the same operations; `health.refresh` is a round at once (§5.2) and succeeds whatever it finds.

### 5.5 Discovery

WS-Discovery (`WsDiscoveryProbe`), only when a person starts the diagnostic action `discover`, never by itself. Not `IDiscovery`: that gives the inventory of a connection,
and the cameras of this one are those of its settings. A list with "add selected" in the wizard is not built; the result is text.

- **Question**: a Probe for `dn:NetworkVideoTransmitter` to 239.255.255.250:3702, from every IPv4 address of the node (at most 16, interfaces that are up, without loopback) or the
  given one. The same one again after 500 ms; answers are taken for 3 s. IPv4 only.
- **An answer** counts when it names the question (`RelatesTo`). Anybody in the network can send one: the camera is offered on the address that the answer came from, with the port and
  the path that it reports for that address, else for another one, `https` before `http`. Name, model and place are read from the scopes `onvif://www.onvif.org/…`. At most 500 cameras.
- **Result**: the cameras that are not in the connection yet, and how many are. They are compared by the address in the settings, so one that is there by its host name is listed again. Cameras in other networks are added by their address.

### 5.6 User and password

- **How they are sent.** As a WS-UsernameToken with PasswordDigest (by the clock of the camera, §5.2.1) until the camera answers 401; from then on as HTTP digest and
  no token any more: ONVIF wants one of the two, never both. RTSP always uses the header. Digest is MD5 or SHA-256, the better of what the camera offers.
- **In clear** (Basic) only over TLS, or when the camera has `allowBasic` in the settings; else the failure is `ClearPasswordOnly`.
- **RTSP**: every connection asks without a sign-in first. A challenge is good for its connection only; an answer to an old one counts as a wrong password at the camera.
- **A refused password** is not sent again by anybody until 2, 4, 8 … 60 min have passed; then by the supervision of the camera alone, one request at a time. Cameras lock a user after
  a few refusals. What needs no user goes on. One try is one request with a token, or the two of a digest.
  - **One place**: every request that shows the password needs a pass of the `AccessGuard` (one for SOAP and pictures, one for RTSP: many cameras have two lists of users), which
    `OnvifClient` and `RtspProbe` take themselves; the caller says for whom it asks (`SignIn`). Without a pass nothing is sent, and the error has the time of the next try.
  - Until the camera has taken the password once, one request shows it and the others wait for the answer. Of requests that were under way together, one refusal counts.
  - **What a camera answers to everybody proves nothing**: `GetServices` and `GetCapabilities` need no user (ONVIF access class PRE_AUTH), so an answer to them does not end the waiting.
  - **A person does not wait after the repair**: new settings and secrets start the connector anew, and the connection test has sessions of its own; both try once at once. Meanwhile the
    state, a command, a diagnostic action and the video tile (`video.camera.signin_refused`) say when the next try is.
  - **Exception**: the stop of a move that the camera had accepted goes out although the password is refused by now, once for each move, and does not count as a try. Else the camera would
    go on turning.
- **The live stream** is opened by go2rtc with the same password, and it has rules of its own (read in the source of 1.11.0, the newest release in December 2026; the later development
  version is the same here):
  - It answers **the first** `WWW-Authenticate` of the camera: Basic when that comes first, also when a digest follows and also without TLS. No setting changes that. So the probe refuses
    such a stream with `passwordInClear` unless the camera has `allowBasic` or the stream is `rtsps`, and the gateway gets the source of a stream only
    when the probe has seen the server of exactly this stream (scheme, host and port): main and sub stream count each for itself, a new address counts as not seen, and so does a
    server that refused the password, wants it in clear or has the wrong certificate by now. A
    camera that changes them later is noticed by the next look at the stream (10 min).
  - It knows digest with MD5 only.
  - With **`rtsps`** to an IP address it does not check the certificate at all; to a host name it takes the authorities of the system. It knows neither our pin nor our authority.
    Our own look at the stream checks the certificate by the settings (`StreamTrust`, with the `ServerCertificate` of the Kernel); so a camera with the wrong one is
    `certificateNotTrusted` and gets nothing from us, and the gateway gets no source. Somebody who steps between node and camera later meets only the check of go2rtc.
- They are in no log, error, diagnostic result or address. An error has a text of ours (`CameraException`) and at most a code of the camera, of letters and digits;
  the reason a camera writes is dropped.

### 5.7 What a camera says is not trusted

- **Sizes**: 1 MiB for an answer to SOAP, 5 MiB for a picture, 64 KiB for one to RTSP. The time limit holds for the whole answer.
- **XML** without DTD and external entities, at most 64 levels deep. Elements are found by their local name.
- **Addresses**: of a reported address only the path, the query and the port are used. The host is the configured one, for services and pictures the scheme too; a
  stream is `rtsp` or `rtsps`. The port of the device service as the camera reports it stands for the configured one, since a router may have translated it; any other
  port is used as reported. Anything else is as if the camera had reported nothing.
- **Redirects** are not followed (`HttpClientOptions.FollowRedirects`).
- **No connection is kept** between two requests: there are thousands of cameras, and many of them take only a few connections.

## 6. Connection test

For up to 5 cameras a round (§5.2) with sessions of its own, that reports and keeps nothing. The message is the one of the first camera that does not work
(`messages.problem.<reason>`: what is wrong and what to do), since the message is what the interface shows. The test fails when none works. The result of each camera is in the steps.

## 7. Diagnostics

Items: `camerasOnline`, `camerasDegraded`, `camerasOffline`, `camerasUnknown` (not asked yet), each a number.

| Action | Arguments | Result |
|---|---|---|
| `discover` | `{ interface? }`: an IPv4 address of the node | §5.5 |
| `probe` | `{ cameraId }` | Services, profiles (token, name, codec, resolution, fps, bitrate, sound, PTZ), the chosen ones, what PTZ can do |
| `topics` | `{ cameraId }` | The topics the camera can send (`GetEventProperties`, at most 256), those received since the start, and what each is used for |
| `rtsp` | `{ cameraId }` | For main and sub stream the address without its query, and codec and sound or why there is none |

None changes a camera. When the camera fails, the result is the same text as in its state. A password that was refused is not sent again (§5.6); the result says when it is tried. `rtsp` takes a camera
and no URL: a person would write the password into one, and the node would connect to any address.

| Error code | When |
|---|---|
| `cameras.diagnostics.unknown_camera` | The connection has no such camera |
| `cameras.diagnostics.switched_off` | The device is switched off: it is not contacted |
| `cameras.diagnostics.without_onvif` | `probe` or `topics` for a camera with RTSP only |
| `cameras.diagnostics.unknown_interface` | The node does not have the address; argument `interfaces` names those it has |
| `cameras.diagnostics.unknown_action` | No such action |

## 8. Observability

| EventId | Level | Message |
|---|---|---|
| 5500 | Information | Camera {CameraId} ONVIF session ready ({Manufacturer} {Model}, {Profiles} profiles) |
| 5501 | Warning | Camera {CameraId} unreachable: {Error} (once, when it is offline) |
| 5502 | Warning | Camera {CameraId} clock drift {Drift} |
| 5503 | Information | Camera {CameraId} answers again |
| 5504 | Warning | Camera {CameraId} answers, but ONVIF does not work: {Error} (once for each reason) |
| 5505 | Warning | Camera {CameraId} answers, but its main stream does not work: {Error} (once for each reason) |
| 5506 | Error | The supervision of camera {CameraId} failed once and goes on |
| 5507 | Information | Camera connector started: {Onvif} cameras with ONVIF, {Rtsp} with RTSP only |
| 5508 | Warning | Camera {CameraId} gives no events: {Error} |
| 5520 | Information | WS-Discovery found {Count} devices on {Interface} |

## 9. Tests

| Id | Layer | Test |
|---|---|---|
| RTSP-U-001 | U | WS-Security UsernameToken digest (spec example vectors), clock offset applied |
| RTSP-U-002 | U | SOAP envelope building and fault parsing (ter:NotAuthorized, ActionNotSupported…) |
| RTSP-U-003 | U | GetServices/GetCapabilities fallback; address rewrite for NAT |
| RTSP-U-004 | U | Profiles selection main/sub by resolution and codec; overrides |
| RTSP-U-005 | U | Media2 then Media ver10 fallback |
| RTSP-U-006 | U | PTZ spaces detection; ContinuousMove/Stop/Presets/Home requests |
| RTSP-U-007 | U | Click-to-centre and area zoom conversion with FOV |
| RTSP-U-008 | U | PullPoint subscription lifecycle: create, renew at 80 %, pull long-poll, recreate on failure |
| RTSP-U-009 | U | Event topic mapping (motion, tamper, digital input) and unknown topics counting |
| RTSP-U-010 | U | Health: time polling, clock drift fault, offline after 3 failures |
| RTSP-U-011 | U | RTSP OPTIONS/DESCRIBE with digest auth; SDP codec parsing (H.264, H.265, MJPEG, audio) |
| RTSP-U-012 | U | Plain RTSP mode inventory and health |
| RTSP-U-013 | U | Video provider capabilities per camera |
| RTSP-U-014 | U | Live source: credentials beside the address and not logged; a camera that was gone is asked first |
| RTSP-U-015 | U | Snapshot via URI with auth, size and JPEG checks |
| RTSP-U-016 | U | ptz commands through ICommandExecutor |
| RTSP-U-017 | U | WS-Discovery probe and ProbeMatch parsing (scopes) |
| RTSP-U-018 | U | TestAsync steps and plain-language messages |
| RTSP-U-019 | U | Diagnostics actions |
| RTSP-U-020 | U | Settings validation; translations coverage; manifest validates |
| RTSP-I-001 | I | `OnvifTestDevice` + MediaMTX with a password: camera imported, live video through VID and the real go2rtc at a viewer, the password in no log (that a browser shows it: VID-I-020) |
| RTSP-I-002 | I | PTZ continuous move, presets, click to centre and command through a real node against the test device (the lock: VID-I-012) |
| RTSP-I-003 | I | Motion events through PullPoint → events and alarm rule |
| RTSP-I-004 | I | The camera forgets the subscription, as after a restart → a new one |
| RTSP-I-005 | I | WS-Discovery finds a camera in a network of the node, by multicast |
| RTSP-I-006 | I | With real cameras, not in CI ([real-machines.md](../tests/real-machines.md)): at least 3 brands, results in [ip-cameras.md](../../docs/integrations/ip-cameras.md) |
| RTSP-C | C | Conformance suite with `OnvifTestDevice` as `IVendorSimulator` |

## 10. Tasks

| Task | Sections | Tests |
|---|---|---|
| T6.07 | all | RTSP-U-001…RTSP-U-020, RTSP-I-001…RTSP-I-006, conformance |
