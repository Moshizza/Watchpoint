import type { ReactNode } from 'react';
import type { RouteObject } from 'react-router';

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
  /** Extra tabs of the device page (`Commands`, `Events`, `Alarms`). */
  deviceTabs?: DeviceTabExtension[];
  /**
   * Wraps the signed-in shell (inside the session guard), for state shared by the extension's routes, tabs and
   * bottom panel, e.g. the one `alarms` subscription behind the console, the device tab and the alarm sounds.
   */
  provider?: (children: ReactNode) => ReactNode;
}

export interface DeviceTabExtension {
  id: string;
  /** Translation key of the tab label (namespace `app`). */
  labelKey: string;
  render(props: { deviceId: string }): ReactNode;
}
