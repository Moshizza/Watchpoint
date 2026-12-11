/**
 * The API of the shell's own pages (`app://local`: profiles, trust, offline, about), exposed by the
 * preload as `window.watchpointShell` on those pages only. The node UI never gets it (spec DSK §6 "IPC").
 */

export interface ProfileView {
  id: string;
  name: string;
  urls: string[];
  trustMode: 'pinnedCa' | 'system';
  /** Pinned site CA in groups of 4, as `wpctl status` shows it. */
  formattedFingerprint: string | undefined;
  /** Provisioned by a policy file: cannot be removed here. */
  readOnly: boolean;
  active: boolean;
  lastUsedAt: string | undefined;
}

export type ProbeErrorCode = 'invalidUrl' | 'unreachable' | 'notANode' | 'invalidCa' | 'caMismatch';

export type ProbeOutcome =
  { kind: 'connected'; profileId: string } | { kind: 'trust' } | { kind: 'error'; code: ProbeErrorCode };

/** What the trust page shows: a first-time prompt (accept or reject) or a blocking "fingerprint changed" page. */
export type TrustPageModel =
  | { kind: 'prompt'; promptId: string; siteName: string | undefined; url: string; formattedFingerprint: string }
  | { kind: 'changed'; profileName: string; expected: string; presented: string | undefined };

export interface OfflineView {
  profileName: string | undefined;
  retry: { attempts: number; nextAttemptAt: number | undefined; attempting: boolean } | undefined;
}

export interface AboutInfo {
  shellVersion: string;
  electron: string;
  chrome: string;
  node: string;
  clientInstanceId: string;
  tokensPersistent: boolean;
}

/** A node found on the local network (spec DSK §10, DNS-SD `_watchpoint._tcp`). */
export interface DiscoveredSite {
  /** DNS-SD instance name. */
  name: string;
  /** TXT `site`, `node`, `v`. */
  site: string | undefined;
  node: string | undefined;
  apiVersion: string | undefined;
  /** What the "Add a site" form probes (`https://wp1.local:8443`). */
  url: string;
}

/** What leaving kiosk mode answered (spec DSK §12). */
export type KioskExitResult = 'ok' | 'denied' | 'unreachable' | 'locked';

/** The active profile's workstation enrolment, as the About page shows it (spec DSK §11). */
export interface WorkstationView {
  profileName: string;
  state: 'notEnrolled' | 'enrolled' | 'unavailable';
  workstationId?: string;
  notAfter?: string;
  expired?: boolean;
  error?: 'invalidCode' | 'unavailable' | 'unreachable' | 'rejected' | 'invalidCertificate';
}

export interface ShellPagesApi {
  profiles(): Promise<ProfileView[]>;
  probe(url: string): Promise<ProbeOutcome>;
  connect(profileId: string): Promise<void>;
  remove(profileId: string): Promise<void>;
  trustModel(): Promise<TrustPageModel | undefined>;
  acceptTrust(promptId: string, name: string): Promise<{ ok: boolean }>;
  rejectTrust(promptId: string): Promise<void>;
  offlineState(): Promise<OfflineView>;
  retryNow(): Promise<void>;
  about(): Promise<AboutInfo>;
  /** Listens for nodes on the local network for 3 s (spec DSK §10). */
  discover(): Promise<DiscoveredSite[]>;
  /** The active profile's workstation enrolment; undefined without an active profile. */
  workstation(): Promise<WorkstationView | undefined>;
  /** Enrols this workstation for the active profile with a one-time code (spec DSK §11). */
  enrollWorkstation(code: string): Promise<WorkstationView | undefined>;
  /** Kiosk exit prompt only: checks an administrator with the node, then the shell quits (spec DSK §12). */
  kioskExit(login: string, password: string): Promise<KioskExitResult>;
  /** Kiosk exit prompt only: closes the prompt. */
  kioskCancel(): Promise<void>;
}
