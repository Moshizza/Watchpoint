import { useT } from '@watchpoint/i18n';
import { operationSide, usePermissions, useTabs } from '@watchpoint/operation';
import { useEffect } from 'react';
import { isConfigPermission } from '../shared/routes.ts';

/** Id of the configuration side of the shell. */
export const configurationSide = 'configuration';

/**
 * Top bar switch Operation ⇄ Configuration (UIF §4): shown only with a `config.*` permission, toggled by
 * `Ctrl+Shift+C`. Each side keeps its own tabs.
 */
export function SideSwitch() {
  const t = useT('app');
  const permissions = usePermissions();
  const { side, switchSide } = useTabs();
  const visible = permissions.codes.some(isConfigPermission);
  const other = side === configurationSide ? operationSide : configurationSide;

  useEffect(() => {
    if (!visible) {
      return undefined;
    }
    const onKey = (event: globalThis.KeyboardEvent) => {
      if ((event.ctrlKey || event.metaKey) && event.shiftKey && event.key.toLowerCase() === 'c') {
        event.preventDefault();
        switchSide(other);
      }
    };
    document.addEventListener('keydown', onKey);
    return () => {
      document.removeEventListener('keydown', onKey);
    };
  }, [visible, other, switchSide]);

  if (!visible) {
    return null;
  }
  return (
    <div
      role="radiogroup"
      aria-label={t('config.side.switch')}
      className="flex rounded border border-wp-border text-sm"
      data-testid="side-switch"
    >
      {[operationSide, configurationSide].map((id) => (
        <button
          key={id}
          type="button"
          role="radio"
          aria-checked={side === id}
          title={t('config.side.shortcut')}
          className={side === id ? 'bg-wp-accent px-2 py-0.5 text-wp-accent-fg' : 'px-2 py-0.5'}
          onClick={() => {
            switchSide(id);
          }}
        >
          {t(`config.side.${id}`)}
        </button>
      ))}
    </div>
  );
}
