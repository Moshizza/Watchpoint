/** Result of probing a node: its `/api/v1/system/info`. */
export interface NodeInfo {
  siteName?: string | null;
  nodeName?: string;
  version?: string;
}

export type Probe = (baseUrl: string, timeoutMs: number) => Promise<NodeInfo>;

export interface Reachable {
  url: string;
  index: number;
  info: NodeInfo;
}

/** Per-URL timeout of the start-up probe (spec DSK §4.2 step 3). */
export const probeTimeoutMs = 5_000;

/**
 * Tries the profile URLs in order, starting at `startIndex` and wrapping around once, and returns the
 * first that answers (spec DSK §4.2 steps 3–5, DSK-U-002). URLs the shell may not use are skipped.
 */
export async function selectReachable(
  urls: readonly string[],
  probe: Probe,
  options: { startIndex?: number; allowed?: (url: string) => boolean } = {},
): Promise<Reachable | undefined> {
  const start = options.startIndex ?? 0;
  for (let step = 0; step < urls.length; step++) {
    const index = (start + step) % urls.length;
    const url = urls[index];
    if (url === undefined || (options.allowed !== undefined && !options.allowed(url))) {
      continue;
    }
    try {
      return { url, index, info: await probe(url, probeTimeoutMs) };
    } catch {
      // Unreachable, timed out or refused by certificate verification: try the next one.
    }
  }
  return undefined;
}

/** After the UI lost the node at `currentIndex`: the next reachable URL, the current one last. */
export function failover(
  urls: readonly string[],
  currentIndex: number,
  probe: Probe,
  allowed?: (url: string) => boolean,
) {
  return selectReachable(urls, probe, { startIndex: currentIndex + 1, ...(allowed ? { allowed } : {}) });
}
