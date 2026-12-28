import { text, type Raw } from '../commands/model.ts';
import type { CameraExport } from './api.ts';

export const exportsPath = '/api/v1/video/exports';
export const approvalsPath = '/api/v1/video/exports/approvals';

/** The kind of file, as people know it. */
export const formatName = (format: string): string => (format.split('/').at(-1) ?? format).toUpperCase();

/** It did not end: it can be cancelled. */
export const isOpen = ({ state }: Pick<CameraExport, 'state'>): boolean =>
  state === 'waiting' || state === 'starting' || state === 'running' || state === 'awaitingApproval';

/** Item of the live topic `videoExports`: where an export is. */
export interface ExportLiveItem {
  readonly id: string;
  readonly state: CameraExport['state'];
  readonly progress: number;
}

export const decodeExport = (raw: Raw): ExportLiveItem => ({
  id: text(raw[0]),
  state: text(raw[1]) as ExportLiveItem['state'],
  progress: Number(raw[2]),
});
