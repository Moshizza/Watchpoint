import { compose } from './infra.ts';

const base = 'dc=corp,dc=example';
const adminDn = `cn=admin,${base}`;
const adminSecret = 'E2e-Ldap-Admin-1';

/** The company directory of E-026 (compose/e2e.yml, fixtures/ldap/seed.ldif). Development values, loopback only. */
export const directory = {
  login: 'guard7',
  password: 'E2e-Directory-7!',
  guards: `cn=guards,ou=groups,${base}`,
  bindSecret: adminSecret,
  /** The `ldap` part of the provider (IDN §8). */
  settings: {
    servers: ['ldap://127.0.0.1:10389'],
    tls: 'none',
    allowInsecure: true,
    bindDn: adminDn,
    userSearchBase: `ou=people,${base}`,
    userFilter: '(&(objectClass=inetOrgPerson)(uid={login}))',
    groupMembership: 'groupSearch',
    groupSearchBase: `ou=groups,${base}`,
    groupFilter: '(member={dn})',
    attributes: { displayName: 'displayName', email: 'mail', uniqueId: 'entryUUID' },
  },
} as const;

/** Starts the directory with the entries of the fixture, or stops it (what was changed in it is gone then). */
export async function directoryServer(action: 'start' | 'stop'): Promise<void> {
  await (action === 'start'
    ? compose('--profile', 'directory', 'up', '-d', '--wait', 'openldap')
    : compose('--profile', 'directory', 'rm', '-sfv', 'openldap'));
}

/** Takes a person out of a group of the directory. */
export async function leaveDirectoryGroup(login: string, group: string): Promise<void> {
  const change = [`dn: ${group}`, 'changetype: modify', 'delete: member', `member: uid=${login},ou=people,${base}`, ''];
  await compose(
    '--profile',
    'directory',
    'exec',
    '-T',
    'openldap',
    'sh',
    '-c',
    'printf "%s\\n" "$@" | ldapmodify -x -H ldap://127.0.0.1 -D "$0" -w "$LDAP_ADMIN_PASSWORD"',
    adminDn,
    ...change,
  );
}
