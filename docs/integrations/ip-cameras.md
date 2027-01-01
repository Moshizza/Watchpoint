# IP cameras without a video management system

Cameras that Watchpoint reaches itself, over ONVIF or with the address of their RTSP stream: live video, pictures, PTZ, presets, and what the
camera tells by itself (motion, inputs, tampering). There is no recording: for that a video management system is needed.

The package is `watchpoint.integration.cameras`; its short guide is in the package (English, French, Arabic). The design is in
[C-RTSP](../../Architecture/specs/C-RTSP-rtsp-onvif.md).

## 1. Before you begin

| In the camera | Why |
|---|---|
| Newest firmware, and the clock set by NTP | ONVIF refuses a user when the clocks differ by much. Watchpoint corrects it, but not every camera tells its time. |
| ONVIF and RTSP switched on | Many cameras are delivered with ONVIF switched off. |
| A user for Watchpoint only, with the role *operator* | Many brands have a list of users of its own for ONVIF. *Operator* may move the camera and read events; never use the administrator. |
| HTTPS, if the camera has it | Without it a listener in the network sees the pictures and the commands. Passwords are never sent in clear, unless you allow it for a camera. |
| Authentication, also the one for RTSP, on *digest* only, not "digest and basic" | The live stream is fetched by the media gateway (go2rtc). It sends the password in clear when the camera offers that first. Watchpoint sees it and then shows no video until you change the camera or allow it. |
| A network for cameras only (VLAN), without other devices | It protects what the camera cannot encrypt. See "Encrypted streams" below. |
| A main stream and a smaller sub stream, both H.264 | Watchpoint shows the sub stream in small tiles. H.265 needs less network, but not every browser shows it. |

In the network, the nodes need to reach the HTTP or HTTPS port of each camera (80, 443 or its own) and its RTSP port (554 or its own), both TCP.
For the search also UDP 3702 by multicast, which stays in the network of the node. With several nodes each one needs this, since another one
takes the connection over.

**Encrypted streams (`rtsps`)**: the media gateway does not check the certificate of a camera with an IP address, whatever you enter as pin or authority. With a host name
it accepts the authorities of the operating system of the node, and no others. Watchpoint itself checks the certificate by your settings about every 10 minutes and shows no new video when it
is the wrong one; but somebody who gets between node and camera in the meantime could pretend to be the camera and get the password. Protect the way with a network for cameras only.

## 2. Setting up

1. Under **Integrations** add a connection of the type **IP cameras**. Enter the secrets `user:default` and `password:default`. Cameras with
   other passwords get **credential sets** of their own (`user:<id>`, `password:<id>`).
2. Without HTTPS in the cameras switch on **Allow HTTP without encryption**. With HTTPS and a certificate of the camera itself enter its public
   key pin for each camera, or the certificate authorities for all of them. This shows the pin:
   `openssl s_client -connect <address>:443 </dev/null | openssl x509 -pubkey -noout | openssl pkey -pubin -outform der | openssl dgst -sha256`
3. Save and start it, also without a camera. Then run **Search for cameras** in its diagnostics: it lists the addresses, names and models that are
   not in the connection yet. Cameras in another network are not found that way. A camera that you entered
   by its host name is listed again, by its IP address.
4. Add the cameras to the settings. The list can be imported from CSV, which is the way for hundreds of them. Use an identifier that stays, such
   as `gate-north`: the device hangs on it, not on the address, so a new camera in the same place keeps its history.
5. Run the **connection test**. It tries the first five cameras and says what to do about the first one that does not work.
6. Import the devices. What a camera cannot do is not offered.

One connection takes up to 2,000 cameras.

## 3. Devices, events and commands

| Camera | Watchpoint |
|---|---|
| Camera | Device `video.camera` with make, model, firmware and serial number |
| It answers; password, certificate, profile; ONVIF or stream | `health` with a reason that says what to do |
| Its clock | Fault `clockDrift` from 10 s on |
| Main stream | `video.streaming` |
| Motion | Events `video.motion`, `video.motionEnded` |
| Inputs | Events `video.inputActivated`, `video.inputRestored`, with the number of the input |
| Tampering, covered or turned away | `tamper.tampered`, events `tamper.tamper`, `tamper.tamperRestored` |
| PTZ | By hand in the video tile; commands `ptz.gotoPreset`, `ptz.home` for automations |

Events are off until **Events** is switched on for a camera. What counts as motion is set in the camera: areas, sensitivity, time. An alarm rule
with the trigger `video.motion` and the end `video.motionEnded` shows a motion as one alarm.

**Some cameras never say that a motion has ended.** An alarm that waits for that end stays active: choose the end **Immediately** for this model, so that each motion is an alarm
that is over at once and stays in the list until somebody acknowledges it. (An alarm rule has no end after a time.) Try it once with each model: walk through the picture and look
in the events whether "Motion ended" comes. Watchpoint shows the name of the motion area or the input in the title of the event, so give them names in the camera.

## 4. When something does not work

| What you see | What to do |
|---|---|
| The camera does not answer | Open its page from the node, not from your own computer. Check the port and the firewall between node and camera. |
| It refuses the password | Look whether the user is in the **ONVIF** list of the camera too. Watchpoint waits 2, 4, 8 … 60 min between two tries, so that the camera does not lock the user; new settings or a new password are tried at once, and so does the connection test. If you changed the password **in the camera**, run the connection test, then switch the connection off and on. |
| It asks for the password without encryption | Set the authentication of the camera, also for RTSP, to digest only. **Allow the unencrypted password** is the last choice. |
| ONVIF works, the stream does not | Run **Check the video streams**. `404` is a wrong address or profile, `Unreachable` a closed port. |
| The wrong profile is shown | Run **What a camera has** and enter the token of the wanted profile as main or sub profile. |
| An alarm of a motion does not end | The camera does not say that the motion has ended: choose **Immediately** as the end of the rule (section 3). |
| No motion arrives | Run **Events of a camera**. What is not under "can send" is switched off in the camera or not supported. What is there without an arrow is not used by Watchpoint: tell us brand, model and the line. |
| A camera without ONVIF, or with a faulty one | Type `rtsp` with the address of the stream from the manual of the camera. PTZ and events are then not possible. |

## 5. What has to be tried with real cameras

Development and CI use a camera made for the tests. What only real ones show is in the
[list for real machines](../../Architecture/tests/real-machines.md): at least three brands, with the table of results here.

| Brand and model | Firmware | Live | PTZ | Events | Notes |
|---|---|---|---|---|---|
| none tried yet | | | | | |
