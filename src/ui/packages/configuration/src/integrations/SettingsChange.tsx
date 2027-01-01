import { useT } from '@watchpoint/i18n';
import { Table } from '@watchpoint/ui';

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
    <Table data-testid="settings-change">
      <thead>
        <tr>
          <th scope="col">{t('config.integrations.upgrades.setting')}</th>
          <th scope="col">{t('config.integrations.upgrades.before')}</th>
          <th scope="col">{t('config.integrations.upgrades.after')}</th>
        </tr>
      </thead>
      <tbody>
        {keys.map((key) => (
          <tr key={key}>
            {[key, text(props.before[key]), text(props.after[key])].map((cell, index) => (
              <td key={index} className="align-top">
                <code dir="ltr">{cell}</code>
              </td>
            ))}
          </tr>
        ))}
      </tbody>
    </Table>
  );
}
