import type { NewSiteProfile, SiteProfile } from '../profiles/profile.ts';

export interface PendingTrust {
  id: string;
  url: string;
  siteName: string | undefined;
  fingerprint: string;
  formattedFingerprint: string;
  caCertificatePem: string;
}

/** What the trust page shows: a first-time prompt (accept or reject) or a blocking "fingerprint changed" page. */
export type TrustPageModel =
  | { kind: 'prompt'; promptId: string; siteName: string | undefined; url: string; formattedFingerprint: string }
  | { kind: 'changed'; profileName: string; expected: string; presented: string | undefined };

/**
 * Pending trust decisions (spec DSK §4.3). Only an explicit acceptance of a pending first-time prompt
 * stores a pin; prompts are single-use and expire. A changed fingerprint never yields a prompt: the page
 * model has no prompt id, so there is nothing to accept, and the profile must be removed and re-added.
 */
export class TrustPrompts {
  private readonly pending = new Map<string, PendingTrust & { expiresAt: number }>();
  private readonly options: { newId: () => string; now?: () => number; ttlMs?: number };

  constructor(options: { newId: () => string; now?: () => number; ttlMs?: number }) {
    this.options = options;
  }

  open(trust: Omit<PendingTrust, 'id'>): TrustPageModel & { kind: 'prompt' } {
    const id = this.options.newId();
    this.pending.set(id, { ...trust, id, expiresAt: this.now() + (this.options.ttlMs ?? 10 * 60_000) });
    return {
      kind: 'prompt',
      promptId: id,
      siteName: trust.siteName,
      url: trust.url,
      formattedFingerprint: trust.formattedFingerprint,
    };
  }

  /** The profile to create from an accepted prompt; undefined for an unknown, used or expired prompt. */
  accept(id: string, name: string): NewSiteProfile | undefined {
    const trust = this.take(id);
    if (trust === undefined) {
      return undefined;
    }
    return {
      name: name.trim() === '' ? (trust.siteName ?? new URL(trust.url).hostname) : name.trim(),
      urls: [trust.url],
      trustMode: 'pinnedCa',
      caFingerprintSha256: trust.fingerprint,
      caCertificatePem: trust.caCertificatePem,
    };
  }

  reject(id: string): void {
    this.pending.delete(id);
  }

  /** The blocking page shown when a pinned site presents another CA. */
  static changed(profile: Pick<SiteProfile, 'name'>, expected: string, presented: string | undefined): TrustPageModel {
    return { kind: 'changed', profileName: profile.name, expected, presented };
  }

  private take(id: string): PendingTrust | undefined {
    const trust = this.pending.get(id);
    this.pending.delete(id);
    return trust === undefined || trust.expiresAt < this.now() ? undefined : trust;
  }

  private now(): number {
    return this.options.now?.() ?? Date.now();
  }
}
