import type { ApiClient } from '@watchpoint/api-client';
import { ApiError } from '@watchpoint/api-client';

/** `POST /files/uploads` (`UploadDto`, FIL §6.1). */
interface UploadSession {
  uploadId: string;
  chunkSize: number;
  fileId: string | null;
}

interface UploadJob {
  status: 'running' | 'succeeded' | 'failed' | 'cancelled';
  error?: { code: string } | null;
}

const jobPollMs = 1000;

/**
 * Sends a file of any size in pieces (FIL §6.1) and gives its id. `onProgress` gets the part that has arrived, from 0 to 1. What fails is
 * cancelled on the server, so that it takes no space there; so is what `signal` stops, which ends with its reason.
 */
export async function uploadFile(
  api: ApiClient,
  file: { content: Blob; name: string; category: string; contentType: string },
  onProgress?: (part: number) => void,
  signal?: AbortSignal,
): Promise<string> {
  const { content, name, category, contentType } = file;
  signal?.throwIfAborted();
  const session = (
    await api.send<UploadSession>('POST', '/api/v1/files/uploads', {
      body: { name, category, size: content.size, contentType },
    })
  ).body;
  const path = `/api/v1/files/uploads/${encodeURIComponent(session.uploadId)}`;
  try {
    signal?.throwIfAborted();
    for (let first = 0; first < content.size; first += session.chunkSize) {
      const end = Math.min(first + session.chunkSize, content.size);
      await api.send('PUT', path, {
        body: content.slice(first, end),
        headers: { 'Content-Range': `bytes ${first}-${end - 1}/${content.size}` },
      });
      signal?.throwIfAborted();
      onProgress?.(end / content.size);
    }
    const completed = await api.send<{ id?: string; jobId?: string }>('POST', `${path}/complete`);
    signal?.throwIfAborted();
    if (completed.status !== 202) {
      return completed.body.id ?? '';
    }
    await ended(api, completed.body.jobId ?? '', signal);
    return (await api.send<UploadSession>('GET', path)).body.fileId ?? '';
  } catch (failure) {
    await api.send('DELETE', path).catch(() => undefined);
    throw failure;
  }
}

/** A large file is checked by a job. */
async function ended(api: ApiClient, jobId: string, signal?: AbortSignal): Promise<void> {
  for (;;) {
    const job = (await api.send<UploadJob>('GET', `/api/v1/jobs/${encodeURIComponent(jobId)}`)).body;
    signal?.throwIfAborted();
    if (job.status === 'succeeded') {
      return;
    }
    if (job.status !== 'running') {
      throw jobError(job.error?.code ?? 'common.internal');
    }
    await pause(jobPollMs, signal);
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

const jobError = (code: string) => new ApiError({ status: 422, code, messageKey: `errors.${code}` });
