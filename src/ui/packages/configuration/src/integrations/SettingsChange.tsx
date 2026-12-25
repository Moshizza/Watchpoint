import { useT } from '@watchpoint/i18n';

const text = (value: unknown) => (value === undefined ? '—' : JSON.stringify(value));

/** The settings of one connection before and after an upgrade, only what differs. Settings hold no secret. */
export function SettingsChange(props: { before: Record<string, unknown>; after: Record<string, unknown> }) {
  const t = useT('app');
  const keys = [...new Set([...Object.keys(props.before), ...Object.keys(props.after)])]
    .filter((key) => text(props.before[key]) !== text(props.after[key]))
    .sort();
  if (keys.length === 0) {
    return <p className="text-sm text-wp-text-muted">{t('config.integrations.upgrades.noSettingsChange')}</p>;
  }
  return (
    <table className="w-full border-collapse text-sm" data-testid="settings-change">
      <thead>
        <tr>
          <th scope="col" className="text-start font-medium">
            {t('config.integrations.upgrades.setting')}
          </th>
          <th scope="col" className="text-start font-medium">
            {t('config.integrations.upgrades.before')}
          </th>
          <th scope="col" className="text-start font-medium">
            {t('config.integrations.upgrades.after')}
          </th>
        </tr>
      </thead>
      <tbody>
        {keys.map((key) => (
          <tr key={key} className="border-t border-wp-border">
            {[key, text(props.before[key]), text(props.after[key])].map((cell, index) => (
              <td key={index} className="py-1 pe-3 align-top">
                <code dir="ltr">{cell}</code>
              </td>
            ))}
          </tr>
        ))}
      </tbody>
    </table>
  );
}
