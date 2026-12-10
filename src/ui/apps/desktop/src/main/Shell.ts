import { failover, selectReachable, type Probe, type Reachable } from './connect/Failover.ts';
import { OfflineRetry, type Timers } from './connect/OfflineRetry.ts';
import {
  desktopAppUrl,
  isAllowedNodeUrl,
  isInsecureUrl,
  originOf,
  type NewSiteProfile,
  type SiteProfile,
} from './profiles/profile.ts';
import { localOrigin } from './security/Hardening.ts';
import { formatFingerprint } from './trust/certificates.ts';
import type { PinMismatch } from './trust/TrustManager.ts';
import type { OfflineView, ProbeOutcome, ProfileView } from '../shared/shell.ts';
import { ProbeError, type ProbeResult } from './trust/TrustProbe.ts';
import { TrustPrompts, type TrustPageModel } from './trust/TrustPrompts.ts';

/** The shell's own pages, served from `app://local`. */
export type LocalPage = 'profiles' | 'trust' | 'offline' | 'about';

/** The main window as the start-up flow drives it. */
export interface ShellWindow {
  loadRemote(url: string): Promise<void>;
  loadLocal(page: LocalPage): Promise<void>;
  /** Development connection without TLS: flag shown in the title bar (spec DSK §8). */
  setInsecureFlag(insecure: boolean): void;
}

export type View =
  { kind: 'remote'; profileId: string; origin: string; index: number } | { kind: 'local'; page: LocalPage };

export interface ProfileList {
  list(): SiteProfile[];
  get(id: string): SiteProfile | undefined;
  lastUsed(): SiteProfile | undefined;
  add(input: NewSiteProfile): SiteProfile;
  remove(id: string): void;
  touch(id: string): void;
}

export interface ShellOptions {
  profiles: ProfileList;
  tokens: { removeProfile(profileId: string): void };
  prompts: TrustPrompts;
  window: ShellWindow;
  /** `GET /api/v1/system/info` through the UI session (pinning applies). */
  probeNode: Probe;
  /** Inspects a new site in an isolated session (TrustProbe). */
  probeSite(url: string): Promise<ProbeResult>;
  timers: Timers;
  /** Unpackaged build: plain HTTP to loopback allowed (spec DSK §8). */
  development: boolean;
  /** `WATCHPOINT_DEV_URL`: development only, used as the start profile. */
  developmentUrl?: string | undefined;
  /**
   * Kiosk mode (spec DSK §12): the window shows this profile only, at `route`; the profile list cannot be
   * changed and no other profile can be connected from the shell's pages.
   */
  kiosk?: { profileId: string; route?: string | undefined } | undefined;
  log?: (message: string) => void;
}

/**
 * The start-up and connection flow of the main window (spec DSK §4.2): last used profile → first
 * reachable node → node UI; no profile → profiles page; no node → offline page with automatic retry;
 * pinned CA changed → blocking trust page. Electron-free so the flow is unit-tested; main.ts wires it.
 */
export class Shell {
  private readonly options: ShellOptions;
  private activeId: string | undefined;
  private current: View = { kind: 'local', page: 'profiles' };
  private trust: TrustPageModel | undefined;
  private mismatch: PinMismatch | undefined;
  private retry: OfflineRetry | undefined;
  private connecting = 0;

  constructor(options: ShellOptions) {
    this.options = options;
  }

  get view(): View {
    return this.current;
  }

  /** The profile whose nodes the window connects to (its pins are checked first). */
  activeProfile(): SiteProfile | undefined {
    return this.activeId === undefined ? undefined : this.options.profiles.get(this.activeId);
  }

  /** The node origin shown in the window, undefined while a local page is shown. */
  activeOrigin(): string | undefined {
    return this.current.kind === 'remote' ? this.current.origin : undefined;
  }

  /** What IPC checks the window's sender against (spec DSK §6 "IPC"). */
  senderContext(): { profileId: string | undefined; expectedOrigin: string } {
    return this.current.kind === 'remote'
      ? { profileId: this.current.profileId, expectedOrigin: this.current.origin }
      : { profileId: undefined, expectedOrigin: localOrigin };
  }

  async start(): Promise<void> {
    const kiosk = this.options.kiosk;
    if (kiosk !== undefined) {
      if (this.options.profiles.get(kiosk.profileId) === undefined) {
        this.options.log?.(`kiosk: profile ${kiosk.profileId} is not provisioned`);
        await this.showLocal('offline');
        return;
      }
      await this.connect(kiosk.profileId);
      return;
    }
    const development = this.developmentProfile();
    const profile = development ?? this.options.profiles.lastUsed();
    if (profile === undefined) {
      await this.showLocal('profiles');
      return;
    }
    await this.connect(profile.id);
  }

  /** Connects the window to a profile (start-up, profiles page, after accepting trust). */
  async connect(profileId: string): Promise<void> {
    if (this.refusedByKiosk(profileId)) {
      return;
    }
    const profile = this.options.profiles.get(profileId);
    if (profile === undefined) {
      await this.showLocal('profiles');
      return;
    }
    const attempt = ++this.connecting;
    this.stopRetry();
    this.activeId = profile.id;
    this.mismatch = undefined;
    this.trust = undefined;
    const reachable = await selectReachable(profile.urls, this.options.probeNode, { allowed: this.allowed });
    if (attempt !== this.connecting) {
      return; // Superseded by another connect (user switched profile meanwhile).
    }
    if (reachable !== undefined) {
      await this.load(profile, reachable);
      return;
    }
    await this.unreachable(profile);
  }

  /** The node UI lost its node (spec DSK §4.2 step 5): reload on the next reachable URL. */
  async failover(senderProfileId: string): Promise<void> {
    const view = this.current;
    const profile = this.activeProfile();
    if (view.kind !== 'remote' || profile === undefined || view.profileId !== senderProfileId) {
      return;
    }
    const attempt = ++this.connecting;
    this.options.log?.(`node lost on ${profile.name}; trying the next URL`);
    const next = await failover(profile.urls, view.index, this.options.probeNode, this.allowed);
    if (attempt !== this.connecting) {
      return;
    }
    if (next !== undefined) {
      await this.load(profile, next);
      return;
    }
    await this.unreachable(profile);
  }

  /** A main-frame load of the node UI failed. */
  loadFailed(): Promise<void> {
    return this.current.kind === 'remote' ? this.failover(this.current.profileId) : Promise.resolve();
  }

  /** From TrustManager: a pinned host presented another CA. */
  pinMismatch(mismatch: PinMismatch): void {
    if (mismatch.profileId !== this.activeId) {
      return;
    }
    this.mismatch = mismatch;
    if (this.current.kind === 'remote') {
      this.connecting++;
      void this.showChanged();
    }
  }

  // Local pages (IPC audience "local").

  profilesView(): ProfileView[] {
    return this.options.profiles.list().map((profile) => ({
      id: profile.id,
      name: profile.name,
      urls: profile.urls,
      trustMode: profile.trustMode,
      formattedFingerprint: profile.caFingerprintSha256 && formatFingerprint(profile.caFingerprintSha256),
      readOnly: profile.readOnly === true,
      active: profile.id === this.activeId,
      lastUsedAt: profile.lastUsedAt,
    }));
  }

  /** "Add site" on the profiles page (spec DSK §4.2 step 2, §4.3). */
  async probe(url: string): Promise<ProbeOutcome> {
    if (this.options.kiosk !== undefined) {
      return { kind: 'error', code: 'invalidUrl' }; // Kiosk mode: no new site (spec DSK §12).
    }
    if (!this.allowed(url)) {
      return { kind: 'error', code: 'invalidUrl' };
    }
    const base = new URL(url).origin;
    const existing = this.options.profiles.list().find((profile) => profile.urls.some((u) => originOf(u) === base));
    if (existing !== undefined) {
      await this.connect(existing.id);
      return { kind: 'connected', profileId: existing.id };
    }
    let result: ProbeResult;
    try {
      result = await this.options.probeSite(base);
    } catch (error) {
      return { kind: 'error', code: error instanceof ProbeError ? error.code : 'unreachable' };
    }
    if (result.trust === 'system') {
      const profile = this.options.profiles.add({
        name: result.siteName ?? new URL(base).hostname,
        urls: [base],
        trustMode: 'system',
      });
      this.options.log?.(`profile ${profile.id} added (system trust)`);
      await this.connect(profile.id);
      return { kind: 'connected', profileId: profile.id };
    }
    this.trust = this.options.prompts.open({
      url: base,
      siteName: result.siteName,
      fingerprint: result.fingerprint,
      formattedFingerprint: result.formattedFingerprint,
      caCertificatePem: result.caCertificatePem,
    });
    this.options.log?.(`trust: prompt for ${base}, site CA ${result.fingerprint}`);
    await this.showLocal('trust');
    return { kind: 'trust' };
  }

  /** Menu: the profiles or about page; the node connection is dropped until the user connects again. */
  async showPage(page: 'profiles' | 'about'): Promise<void> {
    this.connecting++;
    this.stopRetry();
    await this.showLocal(page);
  }

  trustModel(): TrustPageModel | undefined {
    return this.trust;
  }

  /** The user confirmed the fingerprint matches: store the pinned profile and connect. */
  async acceptTrust(promptId: string, name: string): Promise<{ ok: boolean }> {
    const input = this.options.prompts.accept(promptId, name);
    if (input === undefined) {
      return { ok: false };
    }
    const profile = this.options.profiles.add(input);
    this.trust = undefined;
    this.options.log?.(`trust: accepted site CA ${input.caFingerprintSha256 ?? ''} for profile ${profile.id}`);
    await this.connect(profile.id);
    return { ok: true };
  }

  rejectTrust(promptId: string): void {
    this.options.prompts.reject(promptId);
    this.trust = undefined;
    this.options.log?.('trust: prompt rejected');
  }

  remove(profileId: string): void {
    if (this.options.kiosk !== undefined) {
      this.options.log?.('kiosk: removing a profile refused');
      return;
    }
    this.options.profiles.remove(profileId);
    this.options.tokens.removeProfile(profileId);
    if (profileId === this.activeId) {
      this.activeId = undefined;
      this.connecting++;
      this.stopRetry();
      void this.showLocal('profiles');
    }
  }

  /**
   * The node to talk to for the active profile from a shell page (workstation enrolment, DSK §11): the one
   * shown, else the first reachable URL. Undefined without an active profile or a reachable node.
   */
  async activeNodeOrigin(): Promise<string | undefined> {
    if (this.current.kind === 'remote') {
      return this.current.origin;
    }
    const profile = this.activeProfile();
    if (profile === undefined) {
      return undefined;
    }
    const reachable = await selectReachable(profile.urls, this.options.probeNode, { allowed: this.allowed });
    return reachable === undefined ? undefined : originOf(reachable.url);
  }

  offlineState(): OfflineView {
    return { profileName: this.activeProfile()?.name, retry: this.retry?.state };
  }

  async retryNow(): Promise<void> {
    await this.retry?.retryNow();
  }

  private refusedByKiosk(profileId: string): boolean {
    const kiosk = this.options.kiosk;
    if (kiosk === undefined || kiosk.profileId === profileId) {
      return false;
    }
    this.options.log?.('kiosk: connecting to another profile refused');
    return true;
  }

  private readonly allowed = (url: string) => isAllowedNodeUrl(url, this.options.development);

  private developmentProfile(): SiteProfile | undefined {
    const url = this.options.developmentUrl;
    if (!this.options.development || !url || !this.allowed(url)) {
      return undefined;
    }
    const base = new URL(url).origin;
    return (
      this.options.profiles.list().find((profile) => profile.urls.some((u) => originOf(u) === base)) ??
      this.options.profiles.add({ name: 'Development', urls: [base], trustMode: 'system' })
    );
  }

  private async load(profile: SiteProfile, reachable: Reachable): Promise<void> {
    this.stopRetry();
    this.options.profiles.touch(profile.id);
    this.current = { kind: 'remote', profileId: profile.id, origin: originOf(reachable.url), index: reachable.index };
    this.options.window.setInsecureFlag(isInsecureUrl(reachable.url));
    this.options.log?.(`profile ${profile.id}: node ${originOf(reachable.url)} reached`);
    await this.options.window.loadRemote(desktopAppUrl(reachable.url, profile.id, this.options.kiosk?.route));
  }

  private async unreachable(profile: SiteProfile): Promise<void> {
    if (this.mismatch !== undefined) {
      await this.showChanged();
      return;
    }
    this.options.log?.(`profile ${profile.id}: no node reachable`);
    this.retry = new OfflineRetry({
      timers: this.options.timers,
      attempt: async () => {
        const reachable = await selectReachable(profile.urls, this.options.probeNode, { allowed: this.allowed });
        if (reachable === undefined || this.activeId !== profile.id) {
          if (this.mismatch !== undefined) {
            this.stopRetry();
            await this.showChanged();
          }
          return false;
        }
        await this.load(profile, reachable);
        return true;
      },
    });
    await this.showLocal('offline');
    this.retry.start();
  }

  private async showChanged(): Promise<void> {
    const profile = this.activeProfile();
    const mismatch = this.mismatch;
    if (profile === undefined || mismatch === undefined) {
      return;
    }
    this.stopRetry();
    this.options.log?.(
      `trust: pinned CA changed for profile ${profile.id} (${mismatch.reason}); expected ${mismatch.expected}, presented ${mismatch.presented ?? 'none'}`,
    );
    this.trust = TrustPrompts.changed(
      profile,
      formatFingerprint(mismatch.expected),
      mismatch.presented && formatFingerprint(mismatch.presented),
    );
    await this.showLocal('trust');
  }

  private async showLocal(page: LocalPage): Promise<void> {
    this.current = { kind: 'local', page };
    this.options.window.setInsecureFlag(false);
    await this.options.window.loadLocal(page);
  }

  private stopRetry(): void {
    this.retry?.stop();
    this.retry = undefined;
  }
}
