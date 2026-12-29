import type { LocalizedName } from '@watchpoint/model';

type Raw = readonly unknown[];

/** What the list of automations says of one (`GET /automations`, AUT §11). */
export interface AutomationInfo {
  readonly id: string;
  readonly name: LocalizedName;
  readonly enabled: boolean;
  readonly canRun: boolean;
  readonly trigger: string;
  readonly parameters?: readonly StartParameter[];
  readonly mayStart: boolean;
  readonly needsStepUp: boolean;
  readonly mayControl?: boolean;
}

/** What is asked for at a start by hand. */
export interface StartParameter {
  readonly name: string;
  /** `bool`, `int`, `decimal` or `string`. */
  readonly type: string;
  readonly required: boolean;
}

export const openStatuses = ['requested', 'queued', 'running', 'held'] as const;
export const endedStatuses = ['succeeded', 'failed', 'cancelled', 'timedOut', 'skipped'] as const;
export type RunStatus = (typeof openStatuses)[number] | (typeof endedStatuses)[number];

export const isOpen = (status: string) => (openStatuses as readonly string[]).includes(status);

/** A run, or a start that did not run (`GET /automation-runs`). */
export interface AutomationRun {
  readonly id: string;
  readonly automationId: string;
  readonly automationName: LocalizedName;
  readonly version: number | null;
  readonly status: RunStatus;
  readonly trigger: string | null;
  readonly deviceId: string | null;
  readonly alarmId: string | null;
  readonly startedByName: string | null;
  readonly requestedAt: string;
  readonly startedAt: string | null;
  readonly finishedAt: string | null;
  readonly error: string | null;
  readonly message: string | null;
  readonly messageLeftOut: boolean;
  /** How many starts the entry stands for. */
  readonly count: number;
  readonly cancelledByName: string | null;
  readonly heldAt: string | null;
  /** The person who holds it; it can be held by maintenance too. */
  readonly heldBy: string | null;
  readonly heldByName: string | null;
  readonly inMaintenance: boolean;
  readonly callerRun: string | null;
}

export interface RunStep {
  readonly number: number;
  readonly step: string;
  readonly branch: string | null;
  readonly error: string | null;
  readonly startedAt: string;
  readonly completedAt: string | null;
  readonly commandId: string | null;
  readonly succeeded: number | null;
  readonly failed: number | null;
  /** The pictures it took, of the cameras the person may see. */
  readonly pictures: readonly { readonly fileId: string; readonly cameraId: string }[];
}

/** `GET /automation-runs/{id}`. */
export interface RunDetail {
  readonly run: AutomationRun;
  readonly steps: readonly RunStep[];
  /** The steps it is at now. */
  readonly at: readonly string[];
}

/** An item of the live topic `automationRuns`. */
export interface RunLiveItem {
  readonly id: string;
  readonly automationId: string;
  /** A status that is not over, or `ended`. */
  readonly status: string;
  readonly at: readonly string[];
}

export function decodeRunItem(raw: Raw): RunLiveItem {
  return {
    id: String(raw[0]),
    automationId: String(raw[1]),
    status: String(raw[2]),
    at: Array.isArray(raw[3]) ? raw[3].map(String) : [],
  };
}

/** A question of an automation (`GET /automation-tasks`). */
export interface AutomationTask {
  readonly run: string;
  readonly number: number;
  readonly automationId: string;
  readonly automationName: LocalizedName;
  readonly kind: 'confirm' | 'choose' | 'text';
  readonly text: LocalizedName;
  readonly options: readonly { readonly key: string; readonly label: LocalizedName }[];
  readonly askedAt: string;
  readonly until: string;
  readonly deviceId: string | null;
  readonly alarmId: string | null;
}

/** The time between two moments, as `formatDuration` takes it. */
export function between(from: string, to: string): string {
  const seconds = Math.max(0, Math.round((Date.parse(to) - Date.parse(from)) / 1000));
  const [h, m, s] = [Math.floor(seconds / 3600), Math.floor((seconds % 3600) / 60), seconds % 60];
  return `PT${h > 0 ? `${String(h)}H` : ''}${m > 0 ? `${String(m)}M` : ''}${s > 0 || seconds === 0 ? `${String(s)}S` : ''}`;
}
