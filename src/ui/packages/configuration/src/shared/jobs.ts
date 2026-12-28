import type { ApiClient } from '@watchpoint/api-client';
import { ApiError } from '@watchpoint/api-client';

/** `GET /jobs/{id}` (`JobDto`, API §5.6). */
interface Job {
  status: 'running' | 'succeeded' | 'failed' | 'cancelled';
  /** In per cent. */
  progress?: number;
  result?: unknown;
  error?: { code: string; args?: Record<string, unknown> } | null;
}

const pollMs = 1000;

/** Waits until a job of the server ends and gives its result; `onProgress` gets how far it is, from 0 to 1. A job that failed throws its error. */
export async function jobResult(
  api: ApiClient,
  id: string,
  onProgress?: (part: number) => void,
  signal?: AbortSignal,
): Promise<unknown> {
  for (;;) {
    const job = (await api.send<Job>('GET', `/api/v1/jobs/${encodeURIComponent(id)}`)).body;
    signal?.throwIfAborted();
    if (job.status === 'succeeded') {
      return job.result;
    }
    if (job.status !== 'running') {
      const code = job.error?.code ?? 'common.internal';
      throw new ApiError({ status: 422, code, messageKey: `errors.${code}`, args: job.error?.args ?? {} });
    }
    onProgress?.((job.progress ?? 0) / 100);
    await pause(pollMs, signal);
  }
}

/** Waits, or ends at once when it is stopped. */
const pause = (ms: number, signal?: AbortSignal) =>
  new Promise<void>((resolve) => {
    const done = () => {
      clearTimeout(timer);
      signal?.removeEventListener('abort', done);
      resolve();
    };
    const timer = setTimeout(done, ms);
    signal?.addEventListener('abort', done);
  }).then(() => signal?.throwIfAborted());
