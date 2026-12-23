import { useT } from '@watchpoint/i18n';
import { useCallback, useMemo } from 'react';
import type { Message } from './integrationsApi.ts';

/** The key i18next answers for a missing text: the key itself, or `⟦key⟧` outside production. */
const missing = (text: string, key: string) => text === key || text.startsWith('⟦');

/**
 * Arguments as ICU wants them: the server sends every argument of a message as text, and a plural needs a number.
 */
const icuArgs = (args: Readonly<Record<string, unknown>>) =>
  Object.fromEntries(
    Object.entries(args).map(([name, value]) => [
      name,
      typeof value === 'string' && /^-?(0|[1-9]\d*)(\.\d+)?$/.test(value) ? Number(value) : value,
    ]),
  );

/** `connectTimeoutMs` → "Connect timeout ms": the last resort for an identifier without a text. */
export function readable(id: string): string {
  const words = id
    .split(/[/.:_-]/)
    .at(-1)
    ?.replace(/([a-z0-9])([A-Z])/g, '$1 $2')
    .toLowerCase();
  return words === undefined || words === '' ? id : words.charAt(0).toUpperCase() + words.slice(1);
}

/** Texts of packages and connectors: the packages' own bundles (`types` namespace), then the application's. */
export function useIntegrationTexts() {
  const t = useT('app');
  const types = useT('types');
  const errors = useT('errors');
  const first = useCallback(
    (keys: readonly string[]): string | undefined => {
      for (const key of keys) {
        const text = types(key);
        if (!missing(text, key)) {
          return text;
        }
      }
      return undefined;
    },
    [types],
  );
  return useMemo(() => {
    const settingsKeys = (packageId: string, serverType: string, key: string) => {
      const path = key.replaceAll('/', '.');
      // SCM §3.2 names the first form; the packages shipped so far use the second.
      return [
        [`packages.${packageId}.connectors.${serverType}.settings.${path}`, 'name', 'help'],
        [`packages.${packageId}.settings.${path}`, 'label', 'description'],
      ] as const;
    };
    return {
      packageName: (packageId: string) => first([`packages.${packageId}.name`]) ?? packageId,
      packageDescription: (packageId: string) => first([`packages.${packageId}.description`]),
      /** Name of a server or device type. */
      typeName: (typeId: string) => first([`types.${typeId}.name`]) ?? typeId,
      settingLabel: (packageId: string, serverType: string, key: string) =>
        first(settingsKeys(packageId, serverType, key).map(([base, label]) => `${base}.${label}`)) ?? readable(key),
      settingHelp: (packageId: string, serverType: string, key: string) =>
        first(settingsKeys(packageId, serverType, key).map(([base, , help]) => `${base}.${help}`)),
      groupLabel: (packageId: string, serverType: string, id: string) =>
        first([
          `packages.${packageId}.connectors.${serverType}.groups.${id}.name`,
          `packages.${packageId}.groups.${id}.label`,
        ]) ?? readable(id),
      secretLabel: (packageId: string, serverType: string, id: string) =>
        first([
          `packages.${packageId}.connectors.${serverType}.secrets.${id}.name`,
          `packages.${packageId}.secrets.${id}.label`,
        ]) ?? readable(id),
      actionLabel: (packageId: string, id: string) =>
        first([`packages.${packageId}.diagnostics.actions.${id}.name`, `packages.${packageId}.actions.${id}.name`]) ??
        readable(id),
      /**
       * A message of the server: a package's text, a connection reason or test message of the runtime, or an error
       * code. Without any text the key's last part is shown, never a raw placeholder.
       */
      message: (message: Message | null | undefined): string => {
        if (message == null) {
          return '';
        }
        const args = icuArgs(message.args);
        const own = types(message.key, args);
        if (!missing(own, message.key)) {
          return own;
        }
        const last = message.key.split('.').at(-1) ?? message.key;
        for (const key of [`config.integrations.reasons.${last}`, message.key]) {
          const text = t(key, args);
          if (!missing(text, key)) {
            return text;
          }
        }
        const code = message.key.replace(/^errors\./, '');
        const text = errors(code, args);
        return missing(text, code) ? readable(last) : text;
      },
    };
  }, [t, types, errors, first]);
}

export type IntegrationTexts = ReturnType<typeof useIntegrationTexts>;
