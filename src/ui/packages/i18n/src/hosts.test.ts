import { describe, expect, it } from 'vitest';
import { initI18n } from './index.ts';

// Host states (HostState in Watchpoint.Integrations.Hosting), kinds, audit actions and error codes of IHO (spec IHO §12, §13).
const states = ['stopped', 'starting', 'ready', 'backoff', 'faulted', 'stopping', 'unavailable'];
const kinds = ['isolated', 'remote'];
const auditActions = ['hostPaired', 'hostPairingCodeCreated', 'hostDeleted', 'hostRestarted', 'hostCertificateRenewed'];
const errorCodes = [
  'iho.host.unavailable',
  'iho.host.start_failed',
  'iho.host.crash_loop',
  'iho.host.not_found',
  'iho.host.disabled',
  'iho.host.in_use',
  'iho.protocol.version_unsupported',
  'iho.session.refused',
  'iho.link.timeout',
  'iho.link.lost',
  'iho.pairing.code_invalid',
  'iho.pairing.code_expired',
  'iho.pairing.rate_limited',
  'iho.package.transfer_failed',
  'iho.package.signature_invalid',
];

describe('integration hosts', () => {
  it('IHO-U-050 host states, kinds, audit actions and errors are translated in en, fr and ar', async () => {
    for (const culture of ['en', 'fr', 'ar'] as const) {
      const i18n = await initI18n({ culture });
      const keys = [
        ...states.map((s) => `app:hosts.state.${s}`),
        ...kinds.map((k) => `app:hosts.kind.${k}`),
        ...auditActions.map((a) => `app:audit.action.integrations.${a}`),
        ...errorCodes.map((c) => `errors:${c}`),
      ];
      for (const key of keys) {
        expect(i18n.exists(key), `${culture} ${key}`).toBe(true);
      }

      // Plural forms of the buffer warning resolve (ar has six).
      for (const count of [0, 1, 2, 5, 11, 100]) {
        expect(i18n.t('app:hosts.bufferDropped', { count })).not.toContain('{');
      }
    }

    const en = await initI18n({ culture: 'en' });
    expect(en.t('app:hosts.bufferDropped', { count: 3 })).toBe(
      '3 buffered observations dropped while the host was offline',
    );
    expect(en.t('errors:iho.host.in_use', { host: 'h1' })).toContain('h1');
  });
});
