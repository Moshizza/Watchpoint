import { usePermissions } from '@watchpoint/operation';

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
