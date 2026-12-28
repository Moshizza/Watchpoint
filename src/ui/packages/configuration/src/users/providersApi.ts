import type { ApiClient } from '@watchpoint/api-client';
import { useOperation } from '@watchpoint/operation';
import { useMemo } from 'react';
import type { Page } from './usersApi.ts';

export const tlsModes = ['ldaps', 'startTls', 'none'] as const;
export const membershipModes = ['memberOf', 'nestedMemberOf', 'groupSearch'] as const;

/** LDAP settings (IDN §8). */
export interface LdapSettings {
  servers: string[];
  tls: (typeof tlsModes)[number];
  allowInsecure: boolean;
  caCertificatePem?: string | null;
  certificatePin?: string | null;
  bindDn: string;
  userSearchBase: string;
  userFilter: string;
  groupMembership?: (typeof membershipModes)[number];
  groupSearchBase?: string | null;
  groupFilter?: string | null;
  attributes?: LdapAttributes | null;
}

export interface LdapAttributes {
  displayName: string;
  email: string;
  phone: string;
  language: string;
  uniqueId: string | null;
}

/** OpenID Connect settings (IDN §9). */
export interface OidcSettings {
  issuer: string;
  clientId: string;
  scopes?: string[] | null;
  claims?: { login: string[]; displayName: string; email: string; groups?: string | null } | null;
  confidentialClient: boolean;
  allowInsecureHttp: boolean;
  callbackUrl?: string | null;
}

export interface GroupMapping {
  group: string;
  templateUserId: string | null;
  userGroupIds: string[];
}

/** The settings of a provider as `POST` and `PUT /identity-providers` take them, without the secret. */
export interface ProviderFields {
  name: string;
  kind: 'ldap' | 'oidc';
  enabled: boolean;
  order: number;
  provisioning: 'jit' | 'existingOnly';
  mappings: GroupMapping[];
  ldap: LdapSettings | null;
  oidc: OidcSettings | null;
}

/** `GET /identity-providers` item. */
export interface ProviderRecord extends ProviderFields {
  id: string;
  hasSecret: boolean;
  version: number;
}

export interface ProviderTestStep {
  step: string;
  outcome: 'passed' | 'failed' | 'notChecked';
  reason?: string | null;
}

/** `POST /identity-providers/test` (IDN §8.1). */
export interface ProviderTestResult {
  passed: boolean;
  servers: { address: string; steps: ProviderTestStep[] }[];
  person: {
    displayName: string | null;
    email: string | null;
    phone: string | null;
    groups: string[];
    groupCount: number;
    mappings: number[];
  } | null;
}

/** Without a secret the server keeps, or tests with, the stored one. */
type WithSecret = ProviderFields & { secret?: string };

const path = '/api/v1/identity-providers';

function providersApi(api: ApiClient) {
  const get = async <T>(url: string) => (await api.send<T>('GET', url)).body;
  const one = (id: string) => `${path}/${encodeURIComponent(id)}`;
  return {
    list: async () => (await get<Page<ProviderRecord>>(path)).items,
    get: (id: string) => get<ProviderRecord>(one(id)),
    create: async (body: WithSecret) => (await api.send<ProviderRecord>('POST', path, { body })).body,
    update: async (id: string, body: WithSecret, version: number) =>
      (await api.send<ProviderRecord>('PUT', one(id), { body, headers: { 'If-Match': `"${String(version)}"` } })).body,
    remove: async (id: string) => {
      await api.send('DELETE', one(id));
    },
    test: async (body: { id?: string; provider: WithSecret; login?: string }) =>
      (await api.send<ProviderTestResult>('POST', `${path}/test`, { body })).body,
  };
}

export function useProvidersApi() {
  const { api } = useOperation();
  return useMemo(() => providersApi(api), [api]);
}

export const providerKeys = {
  list: ['users', 'providers'] as const,
  one: (id: string) => ['users', 'provider', id] as const,
};

/** What each kind of directory server usually needs. */
export const directoryPresets = {
  activeDirectory: {
    userFilter: '(&(objectClass=user)(sAMAccountName={login}))',
    groupMembership: 'nestedMemberOf',
    groupFilter: null,
    attributes: null,
  },
  openLdap: {
    userFilter: '(&(objectClass=inetOrgPerson)(uid={login}))',
    groupMembership: 'groupSearch',
    groupFilter: '(member={dn})',
    attributes: {
      displayName: 'displayName',
      email: 'mail',
      phone: 'telephoneNumber',
      language: 'preferredLanguage',
      uniqueId: 'entryUUID',
    },
  },
} as const satisfies Record<string, Partial<LdapSettings>>;

export const newLdap = (): LdapSettings => ({
  servers: [],
  tls: 'ldaps',
  allowInsecure: false,
  caCertificatePem: null,
  certificatePin: null,
  bindDn: '',
  userSearchBase: '',
  groupSearchBase: null,
  ...directoryPresets.activeDirectory,
});

export const newOidc = (): OidcSettings => ({
  issuer: '',
  clientId: '',
  scopes: null,
  claims: null,
  confidentialClient: false,
  allowInsecureHttp: false,
  callbackUrl: null,
});

export const newProvider = (kind: ProviderFields['kind']): ProviderFields => ({
  name: '',
  kind,
  enabled: true,
  order: 0,
  provisioning: 'jit',
  mappings: [],
  ldap: kind === 'ldap' ? newLdap() : null,
  oidc: kind === 'oidc' ? newOidc() : null,
});

/** The defaults of the server, shown when a provider has no claims of its own. */
export const defaultClaims = {
  login: ['preferred_username', 'upn', 'email'],
  displayName: 'name',
  email: 'email',
  groups: null,
} satisfies OidcSettings['claims'];
