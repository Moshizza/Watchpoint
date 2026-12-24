import { useT } from '@watchpoint/i18n';
import { TabLink, usePermissions } from '@watchpoint/operation';
import { buttonClass } from '../../shared/Dialog.tsx';

/** Path of the read-only dashboard on the operation side (`/health` is the server's own endpoint). */
export const operationHealthPath = '/system-health';

/** The top bar link to it, for holders of `admin.health.view` (HLT §9). */
export function HealthLink() {
  const t = useT('app');
  const permissions = usePermissions();
  return permissions.has('admin.health.view') ? (
    <TabLink to={operationHealthPath} className={buttonClass}>
      {t('health.ui.link')}
    </TabLink>
  ) : null;
}
