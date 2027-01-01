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
| A real joystick: its axes and buttons, on Windows, Linux and macOS, also taken out and put in again | The numbers of its axes and buttons are its maker's; here a test gives them | VID §9, T6.06e |
| A real camera that moves: how soon it starts and stops, click in the picture and rectangle | The simulator turns at once, without weight, and its lens has no distortion | VID §9, T6.06e |
| 16 real cameras live in the desktop on a workstation: pictures per second, processor and graphics card | The simulator sends 5 small pictures a second, and there is no graphics card here | VID §8, T6.06f |
| An export of several GB saved in the browser and in the desktop | The simulator makes files of some KB; how long several GB take, and a full disk, only show there | VID §10, FIL §6.6, T6.06g |
| A big scan with a photo in it, near 100 megapixels, and a PDF with Asian text that brings no fonts, as background of a plan, in Electron on Windows | The PDFs of the tests are small drawings; time, memory and the fonts of the system only show there | SYN §9.3, T6.03e2 |
| Two and three nodes on machines of their own, on Linux and Windows: one killed, its network cable pulled, and back; also while the third joins. Commands, events and health of the others, and that nobody is isolated (`no_advertise`) | Here all nodes run on one Linux machine: a kill closes the connections at once, a cable does not, and the servers advertise other addresses to their clients | CLU §4, §4.5, HST §7.4, #886 |
| A publish of 10,000 changes with 100,000 devices on a cluster, while somebody writes on another node; also with the database on a machine of its own | Measured on one node beside its database: the registry is held for up to 7 s. Another node gives up after 10 s (`registry.write.busy`) | REG §6, #901 |
| Windows is shut down (not only the service stopped) while a door has a command and a provider has a message, also with a big site; the same with systemd | Windows gives all services about 20 s together and then ends them; here the node is stopped by a signal on Linux. The results of both must be there after the start | HST §5.3, §6.1, #924 |
| The clock of one of two real nodes is set back by an hour, then the other takes over: no automation or report comes twice, and none that is due is lost | Tests use two services on one store with a clock of their own; the time service of a real system also corrects by itself | SCH §5, #946 |
| Cameras of at least three brands over ONVIF (RTSP-I-006): sign-in with HTTP and HTTPS, what they offer first for RTSP (digest or basic), a wrong clock, H.265 over Media2, the chosen profiles, pictures, PTZ with its stop, presets, motion and inputs, whether the end of a motion is told, a restart; results in [ip-cameras.md](../../docs/integrations/ip-cameras.md) | The camera of the tests is ours and does what the standard says; real ones leave parts out and have topics of their own | C-RTSP, T6.07 |
| How often a real camera refuses a wrong password before it locks the user | Watchpoint waits 2, 4, 8 … 60 min between two tries; how many a brand allows is not written anywhere we can rely on | C-RTSP §5.6, T6.07 |
| The search for cameras on Windows, and in a network with a managed switch | Multicast depends on the firewall of the system and on the switch | C-RTSP §5.5, T6.07 |
| 2,000 cameras in one connection for a day, some hundred of them with events (how many of these one node carries); also when their switch starts anew | Here each test has a few; memory, sockets and the first minutes after everything comes back only show there | C-RTSP §5.2, T6.07 |
| A camera with `rtsps` whose certificate is its own | Read in the source of go2rtc: it does not check it with an IP address. Not tried with a camera | C-RTSP §5.4, T6.07 |
| The access for BI tools with the stores in two or three databases, also on different servers: one password for all, and what the page says when one of them cannot be reached | Each database is tested alone; that they fail one by one only shows with several servers | RPT §7.1, #943 |
| The export folder on a real share: SMB from Windows and from Linux, NFS. Two nodes that write the same name at once; nothing is overwritten, and no file is seen half written | Tests have a local disk. Whether a share has hard links and a rename that does not overwrite is up to its server | RPT §8.6, #943 |
| The same share unplugged while a report is written, and back; and one that is full. What health and the owner are told, and that other reports go out | Here a stream that hangs stands for it, and a small disk in memory was filled by hand | RPT §8.6, #943 |
