// Command shapes of the REST API and of the `commands`, `approvals` and `commandGroups` live topics (spec CMD §9–§11).

export type CommandState =
  | 'requested'
  | 'rejected'
  | 'awaitingApproval'
  | 'queued'
  | 'dispatched'
  | 'succeeded'
  | 'failed'
  | 'timedOut'
  | 'expired'
  | 'cancelled'
  | 'verified'
  | 'unverified';

export type Risk = 'normal' | 'sensitive' | 'critical';

/** States after which nothing more happens to a command. */
export const finalStates: ReadonlySet<CommandState> = new Set([
  'rejected',
  'failed',
  'timedOut',
  'expired',
  'cancelled',
  'verified',
  'unverified',
]);

/** `succeeded` is final unless the command is verified; the UI treats it as final once no verification follows. */
export function isFinal(state: CommandState, verifies = false): boolean {
  return finalStates.has(state) || (state === 'succeeded' && !verifies);
}

export interface CommandFailure {
  category: string;
  /** `errors.<code>` or a package key `packages.<id>.<key>`. */
  messageKey: string;
  args: Record<string, string | null>;
  vendorCode: string | null;
}

/** A command as the live topics carry it (`CommandLiveItem`, positional keys 0–23). */
export interface CommandItem {
  id: string;
  clientCommandId: string | null;
  groupId: string | null;
  deviceId: string;
  /** Command path, e.g. `door.open`. */
  command: string;
  state: CommandState;
  issuerUser: string;
  issuer: Record<string, unknown>;
  arguments: Record<string, unknown>;
  reason: string | null;
  effectiveRisk: Risk;
  priority: string;
  requestedAt: string;
  queuedAt: string | null;
  dispatchedAt: string | null;
  completedAt: string | null;
  verifiedAt: string | null;
  expiresAt: string;
  approvalExpiresAt: string | null;
  approvedBy: string | null;
  /** Display names, as the server knows them now; null for nobody, and for an unknown or deleted user. */
  issuerUserName: string | null;
  approvedByName: string | null;
  attempt: number;
  failure: CommandFailure | null;
}

/** A command group with its counters (`CommandGroupLiveItem`, keys 0–13). */
export interface CommandGroupItem {
  id: string;
  command: string;
  issuerUser: string;
  requestedAt: string;
  total: number;
  succeeded: number;
  failed: number;
  timedOut: number;
  verified: number;
  unverified: number;
  rejected: number;
  pending: number;
  retryOf: string | null;
  completedAt: string | null;
}

/** A child of `GET /api/v1/command-groups/{id}`. */
export interface CommandGroupChild {
  deviceId: string;
  commandId: string | null;
  state: CommandState;
}

/** One entry of `GET /api/v1/devices/{id}/commands`. */
export interface AvailableCommand {
  command: string;
  /** JSON schema of the arguments (MOD parameter schema). */
  parameters: { type?: string; properties?: Record<string, Record<string, unknown>>; required?: string[] };
  effectiveRisk: Risk;
  requiresReason: boolean;
  requiresStepUp: boolean;
  requiresApproval: boolean;
  batchable: boolean;
  /** What an argument value that raises the risk requires (CMD §5 step 5); the server checks again. */
  byArgument?: ArgumentRequirement[];
}

export interface ArgumentRequirement {
  argument: string;
  value: string;
  effectiveRisk: Risk;
  requiresReason: boolean;
  requiresStepUp: boolean;
  requiresApproval: boolean;
}

/** The answer of `POST /api/v1/commands`. */
export interface AcceptedCommand {
  id: string;
  isGroup: boolean;
  state: CommandState;
  targetCount: number;
}

export type Raw = readonly unknown[];

export function text(value: unknown): string {
  return typeof value === 'string' ? value : '';
}

export function maybeText(value: unknown): string | null {
  return typeof value === 'string' ? value : null;
}

export function num(value: unknown): number {
  return typeof value === 'number' ? value : typeof value === 'bigint' ? Number(value) : 0;
}

/** `DateTimeOffset` arrives as `[instant, offsetMinutes]`; a plain timestamp as a `Date`. */
export function maybeTime(value: unknown): string | null {
  const instant = Array.isArray(value) ? (value[0] as unknown) : value;
  if (instant instanceof Date) {
    return instant.toISOString();
  }
  return typeof instant === 'string' ? instant : null;
}

export function time(value: unknown): string {
  return maybeTime(value) ?? '';
}

function json<T>(value: unknown, fallback: T): T {
  if (typeof value !== 'string') {
    return fallback;
  }
  try {
    return JSON.parse(value) as T;
  } catch {
    return fallback;
  }
}

export function decodeCommandItem(raw: Raw): CommandItem {
  return {
    id: text(raw[0]),
    clientCommandId: maybeText(raw[1]),
    groupId: maybeText(raw[2]),
    deviceId: text(raw[3]),
    command: text(raw[4]),
    state: text(raw[5]) as CommandState,
    issuerUser: text(raw[6]),
    issuer: json<Record<string, unknown>>(raw[7], {}),
    arguments: json<Record<string, unknown>>(raw[8], {}),
    reason: maybeText(raw[9]),
    effectiveRisk: text(raw[10]) as Risk,
    priority: text(raw[11]),
    requestedAt: time(raw[12]),
    queuedAt: maybeTime(raw[13]),
    dispatchedAt: maybeTime(raw[14]),
    completedAt: maybeTime(raw[15]),
    verifiedAt: maybeTime(raw[16]),
    expiresAt: time(raw[17]),
    approvalExpiresAt: maybeTime(raw[18]),
    approvedBy: maybeText(raw[19]),
    attempt: num(raw[20]),
    failure: json<CommandFailure | null>(raw[21], null),
    issuerUserName: maybeText(raw[22]),
    approvedByName: maybeText(raw[23]),
  };
}

export function decodeCommandGroupItem(raw: Raw): CommandGroupItem {
  return {
    id: text(raw[0]),
    command: text(raw[1]),
    issuerUser: text(raw[2]),
    requestedAt: time(raw[3]),
    total: num(raw[4]),
    succeeded: num(raw[5]),
    failed: num(raw[6]),
    timedOut: num(raw[7]),
    verified: num(raw[8]),
    unverified: num(raw[9]),
    rejected: num(raw[10]),
    pending: num(raw[11]),
    retryOf: maybeText(raw[12]),
    completedAt: maybeTime(raw[13]),
  };
}

/** Translation key of a command's name or confirmation text (spec SCM §3.2): `armable.arm` → `capabilities.armable.commands.arm.name`. */
export function commandKey(command: string, leaf: 'name' | 'confirm' = 'name'): string {
  const dot = command.indexOf('.');
  const capability = dot < 0 ? command : command.slice(0, dot);
  const id = dot < 0 ? command : command.slice(dot + 1);
  return `types:capabilities.${capability}.commands.${id}.${leaf}`;
}

/** Translation key of a command parameter's name. */
export function commandParameterKey(command: string, parameter: string): string {
  return commandKey(command).replace(/\.name$/, `.parameters.${parameter}.name`);
}

/** A short `name=value` summary of command arguments (WP values `{ k, v }` are unwrapped). */
export function summarizeArguments(args: Record<string, unknown>): string {
  return Object.entries(args)
    .map(([name, value]) => {
      const inner =
        value !== null && typeof value === 'object' && 'v' in value ? (value as { v: unknown }).v : (value as unknown);
      return `${name}=${typeof inner === 'string' ? inner : JSON.stringify(inner)}`;
    })
    .join(', ');
}
