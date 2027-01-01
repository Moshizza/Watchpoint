import { useT } from '@watchpoint/i18n';
import { operationSide, usePermissions, useTabs } from '@watchpoint/operation';
import { Segmented } from '@watchpoint/ui';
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
    <span title={t('config.side.shortcut')} data-testid="side-switch">
      <Segmented
        label={t('config.side.switch')}
        size="sm"
        value={side === configurationSide ? configurationSide : operationSide}
        onChange={switchSide}
        options={[operationSide, configurationSide].map((id) => ({ value: id, label: t(`config.side.${id}`) }))}
      />
    </span>
  );
}
