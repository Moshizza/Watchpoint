import { useQuery } from '@tanstack/react-query';
import { useOperation, usePermissions } from '@watchpoint/operation';

/** Whether the caller may use a permission (UI gating only: the server re-checks and stays the authority). */
export interface PermissionCheck {
  /** True once the caller's permissions are loaded. */
  ready: boolean;
  /** Whether the permission is held somewhere; false until loaded. */
  allowed: boolean;
}

/**
 * Checks `code` against `GET /api/v1/me/permissions` ("anywhere" check, UIF §4). Editors whose rights depend on
 * the scope of an object still send the request: a 403 then shows a translated message in the page (`ConfigPage`).
 */
export function usePermission(code: string): PermissionCheck {
  const permissions = usePermissions();
  return { ready: permissions.ready, allowed: permissions.has(code) };
}

/**
 * Checks `code` for one device (UIF §4, `usePermission(code, target)`): the "anywhere" answer first, then
 * `GET /users/{me}/effective?permission=&device=` (RGT §12) for the device's scope. Read-only outside the scope;
 * the server stays the authority.
 */
export function useDevicePermission(code: string, deviceId: string | undefined): PermissionCheck {
  const anywhere = usePermission(code);
  const { api, auth } = useOperation();
  const userId = auth.session?.user?.['id'];
  const scoped = useQuery({
    queryKey: ['rights', 'effective', userId, code, deviceId],
    enabled: anywhere.allowed && typeof userId === 'string' && deviceId !== undefined && deviceId !== '',
    staleTime: 60_000,
    retry: false,
    queryFn: async () =>
      (
        await api.send<{ allowed: boolean }>(
          'GET',
          `/api/v1/users/${encodeURIComponent(String(userId))}/effective?permission=${encodeURIComponent(code)}&device=${encodeURIComponent(deviceId ?? '')}`,
        )
      ).body,
  });
  if (!anywhere.ready || !anywhere.allowed) {
    return anywhere;
  }
  if (deviceId === undefined || deviceId === '' || typeof userId !== 'string') {
    return anywhere;
  }
  // A failed check (e.g. 403 on the explanation) leaves the decision to the server: editable, the save answers.
  if (scoped.isError) {
    return { ready: true, allowed: true };
  }
  return { ready: scoped.data !== undefined, allowed: scoped.data?.allowed === true };
}
