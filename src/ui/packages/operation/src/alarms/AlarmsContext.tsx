import { useApiQuery } from '@watchpoint/api-client/react';
import { useCulture } from '@watchpoint/i18n';
import { locationPathNames } from '@watchpoint/model';
import { Toaster } from '@watchpoint/ui';
import { createContext, useCallback, useContext, useMemo, useState, type ReactNode } from 'react';
import { useSession } from '../auth/useSession.ts';
import { deviceTitle } from '../shared/names.ts';
import { useDevice, useLocations } from '../shared/queries.ts';
import { AlarmAlerts } from './AlarmAlerts.tsx';
import { useLiveAlarms, type LiveAlarms } from './hooks.ts';

interface AlarmsContextValue {
  /** Every open alarm the user may see (unfiltered `alarms` subscription): sounds, pop-ups, device tabs. */
  live: LiveAlarms;
  /** The signed-in user's id. */
  me: string | undefined;
  /** The alarm whose details are open. */
  openId: string | undefined;
  open(id: string): void;
  close(): void;
  /** The site's time zone and whether it differs from the user's (UIO §7: marker on times). */
  siteZone: string | undefined;
  userZone: string;
}

const AlarmsContext = createContext<AlarmsContextValue | undefined>(undefined);

/** Mounted once by the shell (through the alarms extension), behind the session guard. */
export function AlarmsProvider(props: { children: ReactNode }) {
  const session = useSession();
  const live = useLiveAlarms({});
  const [openId, setOpenId] = useState<string>();
  const site = useApiQuery<{ defaultTimezone?: string }>('/api/v1/site', undefined, { staleTime: 300_000 });
  const me = session?.user?.id;
  const userZone =
    (session?.user?.['timeZone'] as string | null | undefined) ?? Intl.DateTimeFormat().resolvedOptions().timeZone;
  const open = useCallback((id: string) => setOpenId(id), []);
  const close = useCallback(() => setOpenId(undefined), []);
  const value = useMemo(
    () => ({ live, me, openId, open, close, siteZone: site.data?.defaultTimezone, userZone }),
    [live, me, openId, open, close, site.data?.defaultTimezone, userZone],
  );
  return (
    <AlarmsContext.Provider value={value}>
      <AlarmAlerts>{props.children}</AlarmAlerts>
      <Toaster />
    </AlarmsContext.Provider>
  );
}

export function useAlarms(): AlarmsContextValue {
  const value = useContext(AlarmsContext);
  if (value === undefined) {
    throw new Error('AlarmsProvider is missing');
  }
  return value;
}

/** The source device's name and location path (UIO §7 row columns), from the registry caches. */
export function useAlarmSource(deviceId: string | null) {
  const { culture } = useCulture();
  const device = useDevice(deviceId ?? '');
  const locations = useLocations();
  const name = device.data === undefined ? (deviceId ?? '') : deviceTitle(device.data, culture);
  const tree = locations.data?.items;
  const location = tree?.find((l) => l.id === device.data?.locationId);
  const path = location === undefined || tree === undefined ? [] : locationPathNames(location, tree, culture);
  return { name, path, locationId: device.data?.locationId ?? null };
}

interface UserDto {
  id: string;
  login?: string;
  displayName?: string | null;
}

/** A user's display name (`GET /users/{id}`), or `undefined` while unknown or not readable. */
export function useUserName(id: string | null | undefined): string | undefined {
  const query = useApiQuery<UserDto>(
    '/api/v1/users/{id}',
    { path: { id } },
    { enabled: id != null, retry: false, staleTime: 300_000 },
  );
  return query.data === undefined ? undefined : (query.data.displayName ?? query.data.login ?? undefined);
}
