import { useCulture, useT } from '@watchpoint/i18n';
import type { WeakNode } from './licenceApi.ts';

/** The servers with fewer than five hardware parts: which are missing, and what gives them (LIC §5.2). No alarm, only to know. */
export function WeakNodes({ nodes }: { nodes: WeakNode[] }) {
  const t = useT('app');
  const { culture } = useCulture();
  if (nodes.length === 0) {
    return null;
  }
  const hints = (['board', 'disk'] as const).filter((part) => nodes.some((node) => node.missing.includes(part)));
  return (
    <div className="text-sm text-wp-text-muted" data-testid="licence-weak-nodes">
      <ul>
        {nodes.map((node) => (
          <li key={node.nodeId}>
            {t('config.licence.weak.line', {
              node: node.name,
              count: 5 - node.missing.length,
              parts: new Intl.ListFormat(culture).format(
                node.missing.map((part) => t(`config.licence.weak.parts.${part}`)),
              ),
            })}
            {node.missing.length < 2 ? null : <strong className="ms-1">{t('config.licence.weak.few')}</strong>}
          </li>
        ))}
      </ul>
      {hints.map((part) => (
        <p key={part}>{t(`config.licence.weak.${part}`)}</p>
      ))}
      <p>{t('config.licence.weak.help')}</p>
    </div>
  );
}
