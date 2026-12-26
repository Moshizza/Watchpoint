import { execFile } from 'node:child_process';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { promisify } from 'node:util';
import { repoRoot } from './paths.ts';

/**
 * The folder with the pinned go2rtc (deploy/versions.env, VID §4). CI puts the download there from its cache; the script checks its SHA-256
 * and downloads it when it is missing.
 */
export async function mediaPrograms(): Promise<string> {
  const folder = join(tmpdir(), 'watchpoint-test-binaries', 'media');
  const platform = `${process.platform === 'win32' ? 'windows' : process.platform}-${process.arch === 'x64' ? 'amd64' : process.arch}`;
  await promisify(execFile)('bash', [join(repoRoot, 'tools/ci/fetch-media.sh'), platform, folder, 'gateway']);
  return folder;
}

/** The settings of a node with a media gateway. */
export const videoSettings = async (): Promise<Record<string, unknown>> => ({
  Paths: { Binaries: await mediaPrograms() },
  Video: { WebRtcPort: 18555 },
});
