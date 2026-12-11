import { z } from 'zod';

/** A SHA-256 fingerprint as 64 uppercase hex digits (separators removed on input). */
export const fingerprintSchema = z
  .string()
  .transform((value) => value.replace(/[\s:]/g, '').toUpperCase())
  .pipe(z.string().regex(/^[0-9A-F]{64}$/));

export const siteProfileSchema = z.strictObject({
  id: z.uuid(),
  name: z.string().min(1).max(200),
  urls: z
    .array(z.url({ protocol: /^https?$/ }))
    .min(1)
    .max(16),
  caFingerprintSha256: fingerprintSchema.optional(),
  /** The pinned CA itself (public), kept to complete chains whose server does not send its root. */
  caCertificatePem: z
    .string()
    .max(16_384)
    .regex(/^-----BEGIN CERTIFICATE-----[\s\S]+-----END CERTIFICATE-----\s*$/)
    .optional(),
  trustMode: z.enum(['pinnedCa', 'system']),
  lastUsedAt: z.iso.datetime().optional(),
  lastLogin: z.string().max(200).optional(),
});

/** A site the shell can connect to (spec DSK §4.1). Holds no secrets. */
export type SiteProfile = z.infer<typeof siteProfileSchema> & {
  /** Provisioned by a policy file: shown but cannot be edited or removed from the shell. */
  readOnly?: boolean;
};

/** Profile fields a user or a policy file supplies (the id is generated when absent). */
export type NewSiteProfile = Omit<SiteProfile, 'id' | 'readOnly' | 'lastUsedAt' | 'lastLogin'>;

const loopback = new Set(['localhost', '127.0.0.1', '[::1]']);

/**
 * Whether the shell may connect to `url` (spec DSK §8, DSK-U-019): HTTPS always; plain HTTP only to a
 * loopback host and only in development (unpackaged) builds.
 */
export function isAllowedNodeUrl(url: string, development: boolean): boolean {
  let parsed: URL;
  try {
    parsed = new URL(url);
  } catch {
    return false;
  }
  if (parsed.username !== '' || parsed.password !== '') {
    return false;
  }
  if (parsed.protocol === 'https:') {
    return true;
  }
  return parsed.protocol === 'http:' && development && loopback.has(parsed.hostname);
}

/** True when the URL is a development connection without TLS (shown as a flag in the title bar). */
export function isInsecureUrl(url: string): boolean {
  return new URL(url).protocol === 'http:';
}

/** The origin (`scheme://host[:port]`) of a node base URL. */
export function originOf(url: string): string {
  return new URL(url).origin;
}

/** The URL loaded in the main window for a node (spec DSK §4.2 step 3). */
export function desktopAppUrl(baseUrl: string, profileId: string, route?: string): string {
  const url = new URL('/app/desktop/', baseUrl);
  url.searchParams.set('profile', profileId);
  // The start route (kiosk, spec DSK §12) travels in the fragment, read by the desktop UI (`initialRoute`).
  if (route !== undefined) {
    url.hash = route;
  }
  return url.toString();
}
