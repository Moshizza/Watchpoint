/**
 * Removes secrets from a log line (spec DSK §7, DSK-U-015): query strings and fragments of URLs, bearer
 * tokens, JWTs and token-like JSON fields. Applied to every message before it reaches the log file.
 */
export function redact(text: string): string {
  return (
    text
      // URLs: keep scheme, host, port and path only.
      .replace(/\b([a-z][a-z0-9+.-]*:\/\/[^\s"'<>?#]*)[?#][^\s"'<>]*/gi, '$1?[redacted]')
      .replace(/\b(Bearer|Basic)\s+[A-Za-z0-9._~+/=-]+/gi, '$1 [redacted]')
      // JWTs (three base64url parts, the first starting with `eyJ`).
      .replace(/\beyJ[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+\.[A-Za-z0-9_-]*/g, '[redacted-jwt]')
      // "refreshToken": "…", accessToken=…, password: …
      .replace(
        /(["']?(?:access_?token|refresh_?token|id_?token|token|password|secret|authorization|cookie)["']?\s*[:=]\s*)("[^"]*"|'[^']*'|[^\s,}&]+)/gi,
        '$1[redacted]',
      )
  );
}

/** Rotation of the shell log: `shell.log` → `shell.1.log` … `shell.4.log` (5 files of 5 MB, spec DSK §7). */
export const logRotation = { maxSize: 5 * 1024 * 1024, files: 5 } as const;

export interface RotatingFs {
  exists(path: string): boolean;
  rename(from: string, to: string): void;
  remove(path: string): void;
}

/** Shifts the archives so `path` can start empty; the oldest archive is dropped. */
export function rotate(path: string, fs: RotatingFs, files = logRotation.files): void {
  const archive = (n: number) => path.replace(/\.log$/, `.${n}.log`);
  const oldest = archive(files - 1);
  if (fs.exists(oldest)) {
    fs.remove(oldest);
  }
  for (let n = files - 2; n >= 1; n--) {
    if (fs.exists(archive(n))) {
      fs.rename(archive(n), archive(n + 1));
    }
  }
  if (fs.exists(path)) {
    fs.rename(path, archive(1));
  }
}
