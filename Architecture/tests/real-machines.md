# What only a real machine can show

Not tried in development and CI, which have Linux, simulators and one network. It is tried in one go, when Watchpoint is complete.
Who finds something of this kind in a task adds a row here.

| What | Why it needs the real thing | From |
|---|---|---|
| The media gateway (go2rtc) on Windows and macOS | Its interface is a Unix socket there too; supervision and restart depend on the system | VID §4, T6.05 |
| A real camera and a real recorder | The simulator's streams are regular and its recordings complete | VID §4–§7, T6.05 |
| An export with a password, opened with the programs people have | Whether they open it is up to them | VID §7, T6.05 |
| Video by WebRTC in a real Firefox, also in the first minutes after its installation | The Firefox of the tests has no H.264 for WebRTC; a real one loads that part from Mozilla after its start | VID §8, T6.08b |
| H.265 by WebRTC and by MSE on Windows and macOS, and what a machine without a decoder for it says (VID-I-002) | Decoders belong to the graphics card and the system | VID §8, T6.06a |
| WebRTC from a client in another network, and through a firewall that lets TCP 8555 through but not UDP | One machine has no network between client and node | VID §8, T6.06a |
| How long the first picture of a real camera takes | Its key frames can be further apart than the 5 s after which the player changes to MSE | VID §8, T6.06a |
| A camera with less than one picture in 5 s | The player would take it for one that stands still | VID §8, T6.06a |
| A file of more than 1 GB, read on another machine than the one that stored it, also while that one restarts | Tests lower the limit; one machine has no slow network and no second disk that fills up | FIL §8, T9.03 |
| The idle lock when a real computer sleeps and wakes, on Windows, Linux and macOS, also with the lid | The system tells the shell that it sleeps, and shows the last picture when it wakes; here only the clock was changed | UIO §4.2.1, T1.23b |
| Recordings of a real recorder in step, at each of its speeds | The simulator starts at once and exactly where it was asked; a recorder begins at a key frame and later | VID §8, T6.06d |
