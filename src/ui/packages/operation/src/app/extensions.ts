import type { LucideIcon } from 'lucide-react';
import type { ReactNode } from 'react';
import type { RouteObject } from 'react-router';

/** A moment that matters for a device. */
export interface Moment {
  at: string;
}

/** The order of what comes up, the most important first: a question to the operator, alarms, what automations show. */
export const popupLayers = ['question', 'alarm', 'automation'] as const;
export type PopupLayer = (typeof popupLayers)[number];

/**
 * How later parts of the operation UI (alarms, events, commands: UIO §7–§11) plug into the shell without editing it:
 * routes inside the shell, a bottom panel, extra tabs of the device page.
 */
export interface OperationExtension {
  /** Unique id, e.g. `alarms`. */
  id: string;
  /** Routes rendered inside the shell's main area (relative to `/`). */
  routes?: RouteObject[];
  /** Content of the bottom panel (the alarm console from part 2). */
  bottomPanel?: ReactNode;
  /** Entries of the navigator's *Journals* section (UIO §5.1). */
  journals?: JournalLink[];
  /** Entries of the navigator that are screens of their own, below its trees (the synoptic plans, SYN §7). */
  screens?: JournalLink[];
  /** Links a device offers where it is shown: its page, its card, the details of its alarm. */
  deviceActions?: (deviceId: string) => ReactNode;
  /** What is shown of a device on its card and in the details of its alarm; `moment` is when that alarm was raised. */
  deviceContext?: (deviceId: string, moment?: Moment) => ReactNode;
  /** Extra tabs of the device page (`Commands`, `Events`, `Alarms`). */
  deviceTabs?: DeviceTabExtension[];
  /**
   * Wraps the signed-in shell (inside the session guard), for state shared by the extension's routes, tabs and
   * bottom panel, e.g. the one `alarms` subscription behind the console, the device tab and the alarm sounds.
   */
  provider?: (children: ReactNode) => ReactNode;
  /** Items of the top bar, before the user menu (the configuration side switch, UIF §4). */
  topBar?: ReactNode;
  /**
   * A strip under the top bar, in a panel window above the route, for a state the user must not miss (muted alarm
   * sounds, UIO §9). It renders nothing that takes space while there is nothing to say.
   */
  banner?: ReactNode;
  /**
   * What comes up on the screen without being asked for (spec UIO §9.2), above the work. The shell has one place for all of it, in the order of `popupLayers`; each renders
   * nothing while it has nothing to say.
   */
  popups?: Partial<Record<PopupLayer, ReactNode>>;
  /** A second side of the shell with its own tab set and navigator (the configuration side, UIF §4). */
  side?: ShellSideExtension;
  /** Title of a tab showing one of `routes` (translated), or undefined when the path is not one of them. */
  tabTitle?(path: string, t: (key: string, args?: Record<string, unknown>) => string): string | undefined;
}

/**
 * A side of the shell besides operation: paths under `root` open on it, in a tab set of its own, next to its navigator.
 * Switching sides keeps both sides' tabs; the extension's own top bar item offers the switch to the users allowed.
 */
export interface ShellSideExtension {
  /** Whose time zone the side shows its times in, also those in a message: the site's, or the person's. Default `site`. */
  timesOf?: 'site' | 'person';
  /** Side id, e.g. `configuration`. */
  id: string;
  /** Paths of the side start with it, e.g. `/config`. */
  root: string;
  /** Path of the first tab opened on the side. */
  home: string;
  /** The side's navigator. */
  navigator: ReactNode;
  /** Shown under the side's tab content while the side is shown (the configuration draft bar, UIF §5.2). */
  footer?: ReactNode;
  /** Title of a tab showing `path` (translated), or undefined for the path itself. */
  tabTitle?(path: string, t: (key: string, args?: Record<string, unknown>) => string): string | undefined;
}

export interface JournalLink {
  id: string;
  /** Translation key of the entry (namespace `app`). */
  labelKey: string;
  /** A sign before the word. */
  icon?: LucideIcon;
  /** Route the entry opens. */
  path: string;
  /** Whether the entry is shown to a caller holding these permission codes. */
  permitted(codes: readonly string[]): boolean;
}

/** What decides whether a device has a tab. */
export interface DeviceTabFacts {
  /** The capabilities of its type; empty until they are known. */
  capabilities: readonly string[];
  /** The permission codes the caller holds somewhere; the service asks for the device itself. */
  codes: readonly string[];
}

export interface DeviceTabExtension {
  id: string;
  /** Translation key of the tab label (namespace `app`). */
  labelKey: string;
  render(props: { deviceId: string }): ReactNode;
  /** Whether the device has this tab; every device has it when absent. */
  shown?(facts: DeviceTabFacts): boolean;
}
