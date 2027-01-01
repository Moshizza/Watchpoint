# IP cameras (ONVIF, RTSP)

Cameras that are not behind a video management system. Every camera is a device of the type *Camera*.

## Setting up

1. Create a user for Watchpoint in each camera, with the role *operator*. Many cameras have a list of users of their own for ONVIF.
2. Add a connection of the type **IP cameras**. Under **Credential sets** keep `default` or add sets, and enter the secrets
   `user:<id>` and `password:<id>` for each.
3. Add the cameras: with their address (type `onvif`), or with the address of their stream (type `rtsp`). Never write a user or a
   password into an address.
4. Cameras without HTTPS need **Allow HTTP without encryption**. For a camera with a certificate of its own enter the public key pin.
5. Run the connection test. It says for each camera what is wrong and what to do.

## States

| State | Meaning |
|---|---|
| `online` | The camera answers. The fault `clockDrift`: its clock is wrong by more than 10 s. |
| `degraded`, `configError` | It answers, but the settings are wrong: password, certificate, profile. |
| `degraded`, `commFail` | It answers, but ONVIF, the video stream or the events do not work. |
| `offline` | No answer three times in a row. It is asked again after 1 to 5 minutes. |

After a refused password Watchpoint waits 2, 4, 8 … 60 minutes before it tries again, so that the camera does not lock the user.
A new password in the settings is tried at once.

## Events

Switch on **Events** for a camera to get its motion, its inputs and, where it can, tampering. They are events of the device, for alarm
rules and automations. Motion detection itself is set up in the camera. One connection to the camera stays open for it, so switch it on
only where the events are used.
