/**
 * The preload bridge contract, `window.watchpointDesktop` (spec DSK §7). Shared by the preload script,
 * the main-process handlers and the desktop UI bundle (part 1, and part 2's windows, notifications and
 * sound leadership, spec DSK §9).
 */
export interface DesktopInfo {
  shellVersion: string;
  platform: 'win32' | 'linux' | 'darwin';
  profileId: string;
  clientInstanceId: string;
  workstationId?: string;
  /** The computer's name, sent with a sign-in without certificate: shown as not verified (IDN §12). */
  workstationName?: string;
  /** False when the OS offers no secure storage: tokens live only until the shell quits (spec DSK §7). */
  tokensPersistent: boolean;
  /** The shell is in kiosk mode (spec DSK §12): there may be nobody who can click. Shells before it do not say. */
  kiosk?: boolean;
}

/** Workstation identity for the window's profile (spec DSK §11.1). */
export interface WorkstationStatus {
  state: 'notEnrolled' | 'enrolled' | 'unavailable';
  workstationId?: string;
  notAfter?: string;
  expired?: boolean;
  /** Why the last `enroll` failed. */
  error?: 'invalidCode' | 'unavailable' | 'unreachable' | 'rejected' | 'invalidCertificate';
}

/** The node's answer to the certificate sign-in, unchanged; `status: 0`: not possible, sign in the ordinary way. */
export interface WorkstationSignInAnswer {
  status: number;
  body?: unknown;
}

/** Since when nobody touched the person's windows, and whether they are locked (spec UIO §4.2). */
export interface IdleState {
  /** Time of the last input, epoch milliseconds. */
  last: number;
  locked: boolean;
}

export interface WatchpointDesktopBridge {
  getInfo(): Promise<DesktopInfo>;
  tokens: {
    load(userKey: string): Promise<string | undefined>;
    save(userKey: string, token: string | undefined): Promise<void>;
  };
  /** Try the next node URL of the profile and reload the UI there (spec DSK §4.2 step 5). */
  failover(): Promise<void>;
  /** Opens an http(s) URL in the system browser after the user confirmed. */
  openExternal(url: string): Promise<void>;
  windows: {
    /** Opens a shell window on the same node and profile, showing `route` (spec DSK §9). */
    open(route: string, options?: { kind?: 'panel' | 'workspace'; monitor?: number }): Promise<void>;
    /** Signed in (main window): brings back the user's saved window layout. */
    restore(userKey: string): Promise<void>;
    /** Restores, shows and focuses this window (taskbar flash / dock bounce when the OS refuses focus). */
    bringToFront(): Promise<void>;
    /** This window's kind: `main`, or the kind it was opened with. */
    kind(): 'main' | 'panel' | 'workspace';
  };
  /** An OS notification; clicking it brings the main window to front and navigates it to `route`. */
  notify(title: string, body: string, route?: string): Promise<void>;
  sound: {
    /** Whether this window plays the alarm sounds (the most recently focused visible window leads). */
    isLeader(): Promise<boolean>;
    /** Leadership changes; returns the unsubscribe function. */
    onLeaderChange(listener: (leader: boolean) => void): () => void;
  };
  /** The idle lock that all windows of a person share; it outlives the windows and the shell (spec DSK §9). Shells before it have none. */
  idle?: {
    load(userKey: string): Promise<IdleState | undefined>;
    input(userKey: string, at: number): Promise<void>;
    lock(userKey: string, last: number): Promise<IdleState>;
    open(userKey: string, at: number): Promise<void>;
    onChange(listener: (userKey: string, state: IdleState) => void): () => void;
    /** The computer goes to sleep (`false`) and is awake again (`true`). */
    onPower(listener: (awake: boolean) => void): () => void;
  };
  /** Navigation requests from the shell (a notification was clicked); returns the unsubscribe function. */
  onNavigate(listener: (route: string) => void): () => void;
  /** Part 3 (spec DSK §11): enrolment of this workstation for the profile, and the certificate sign-in. */
  workstation: {
    status(): Promise<WorkstationStatus>;
    enroll(code: string): Promise<WorkstationStatus>;
    /** The `POST /api/v1/auth/sign-in` body of a desktop client, sent with the workstation certificate. */
    signIn(body: Record<string, unknown>): Promise<WorkstationSignInAnswer>;
  };
}

/** IPC channel names (main ↔ preload). */
export const channels = {
  getInfo: 'wp:getInfo',
  tokensLoad: 'wp:tokens.load',
  tokensSave: 'wp:tokens.save',
  failover: 'wp:failover',
  openExternal: 'wp:openExternal',
  windowsOpen: 'wp:windows.open',
  windowsRestore: 'wp:windows.restore',
  windowsFront: 'wp:windows.front',
  notify: 'wp:notify',
  soundLeader: 'wp:sound.leader',
  idleLoad: 'wp:idle.load',
  idleInput: 'wp:idle.input',
  idleLock: 'wp:idle.lock',
  idleOpen: 'wp:idle.open',
  workstationStatus: 'wp:workstation.status',
  workstationEnroll: 'wp:workstation.enroll',
  workstationSignIn: 'wp:workstation.signIn',
  // Local pages only (app://local).
  profilesList: 'wp:profiles.list',
  profilesProbe: 'wp:profiles.probe',
  profilesConnect: 'wp:profiles.connect',
  profilesRemove: 'wp:profiles.remove',
  trustModel: 'wp:trust.model',
  trustAccept: 'wp:trust.accept',
  trustReject: 'wp:trust.reject',
  offlineRetry: 'wp:offline.retry',
  offlineState: 'wp:offline.state',
  about: 'wp:about',
  profilesDiscover: 'wp:profiles.discover',
  workstationView: 'wp:workstation.view',
  workstationEnrollLocal: 'wp:workstation.enrollLocal',
  // Kiosk exit prompt only (spec DSK §12).
  kioskExit: 'wp:kiosk.exit',
  kioskCancel: 'wp:kiosk.cancel',
} as const;

/** Events the main process sends to the node UI (main → preload; never invoked by the page). */
export const events = {
  /** `(leader: boolean)`: whether this window plays the alarm sounds. */
  soundLeader: 'wp:event.soundLeader',
  /** `(route: string)`: navigate the operation UI (notification clicked). */
  navigate: 'wp:event.navigate',
  /** `({ userKey, last, locked })`: what a window changed about the idle lock. */
  idle: 'wp:event.idle',
  /** `(awake: boolean)`. */
  power: 'wp:event.power',
} as const;

export type Channel = (typeof channels)[keyof typeof channels];

/** Key of the refresh token used by the operation UI's auth provider (one session per profile). */
export const sessionTokenKey = 'session';
