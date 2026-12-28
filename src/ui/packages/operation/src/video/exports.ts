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

type Raw = Record<string, unknown> | readonly unknown[];

/** The items come by name (JSON) or by place (MessagePack). */
export function decodeExport(raw: Raw): ExportLiveItem {
  const [id, state, progress] = Array.isArray(raw)
    ? (raw as readonly unknown[])
    : ['id', 'state', 'progress'].map((key) => (raw as Record<string, unknown>)[key]);
  return { id: String(id), state: state as ExportLiveItem['state'], progress: Number(progress) };
}
