import { useQuery } from '@tanstack/react-query';
import { useT } from '@watchpoint/i18n';
import { useCallback, useMemo } from 'react';
import { useUsersApi, type PermissionRecord, type UserRecord } from './usersApi.ts';

export const usersKeys = {
  users: ['users', 'list'] as const,
  user: (id: string) => ['users', 'user', id] as const,
  groups: ['users', 'groups'] as const,
  group: (id: string) => ['users', 'group', id] as const,
  permissions: ['users', 'permissions'] as const,
  drift: (ids: readonly string[]) => ['users', 'drift', ...ids] as const,
  effective: (user: string, permission: string, device: string) =>
    ['users', 'effective', user, permission, device] as const,
};

/** Every user (for pickers and names); the grid pages itself. */
export function useAllUsers() {
  const users = useUsersApi();
  return useQuery({ queryKey: usersKeys.users, queryFn: () => users.allUsers(), staleTime: 30_000 });
}

/** User id → display name, for grant sources, members and copy targets. */
export function useUserNames(): (id: string | null | undefined) => string {
  const users = useAllUsers().data;
  const byId = useMemo(() => new Map((users ?? []).map((user) => [user.id, user])), [users]);
  return useCallback(
    (id) => {
      if (id === null || id === undefined || id === '') {
        return '';
      }
      return byId.get(id)?.displayName ?? id;
    },
    [byId],
  );
}

export function useGroupRecords() {
  const users = useUsersApi();
  return useQuery({ queryKey: usersKeys.groups, queryFn: () => users.groups() });
}

/** The permission catalogue (`GET /permissions`), stable for the session. */
export function usePermissionCatalogue() {
  const users = useUsersApi();
  return useQuery({ queryKey: usersKeys.permissions, queryFn: () => users.permissions(), staleTime: Infinity });
}

/** Translated label and description of a permission; the code when neither the catalogue nor a device type has a text for it. */
export function usePermissionText(): {
  label(permission: Pick<PermissionRecord, 'code' | 'labelKey'> | string): string;
  description(permission: Pick<PermissionRecord, 'descriptionKey'>): string;
  family(family: string): string;
} {
  const t = useT('app');
  return useMemo(() => {
    const known = (key: string, fallback: string) => {
      const text = t(key);
      return text.startsWith('⟦') || text === key ? fallback : text;
    };
    // The permissions of the commands come from the device types, and so do their names.
    const named = (code: string) => {
      // `commands.<capability>.<command>`; the id of a capability can have dots itself.
      const parts = /^commands\.(.+)\.([^.]+)$/.exec(code);
      return parts === null ? code : known(`types:capabilities.${parts[1]}.commands.${parts[2]}.name`, code);
    };
    return {
      label: (permission) => {
        const { code, labelKey } =
          typeof permission === 'string'
            ? { code: permission, labelKey: `rights.permission.${permission}.label` }
            : permission;
        return known(labelKey, named(code));
      },
      description: (permission) => known(permission.descriptionKey, ''),
      family: (family) => known(`rights.family.${family}`, family),
    };
  }, [t]);
}

/** Templates first, then people, each by name (source pickers, RGT §10). */
export function templatesFirst(users: readonly UserRecord[]): UserRecord[] {
  return [...users].sort(
    (a, b) =>
      Number(b.kind === 'template') - Number(a.kind === 'template') || a.displayName.localeCompare(b.displayName),
  );
}
