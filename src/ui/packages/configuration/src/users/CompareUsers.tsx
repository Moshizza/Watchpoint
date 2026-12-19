import { useQuery } from '@tanstack/react-query';
import { useT } from '@watchpoint/i18n';
import { useState } from 'react';
import { PageError } from '../shared/ConfigPage.tsx';
import { useAllUsers, usePermissionText } from './queries.ts';
import { useScopeText } from './RightsEditor.tsx';
import { useRightsCopyApi, type UserComparison } from './rightsCopyApi.ts';
import type { GrantRecord } from './usersApi.ts';

const fieldClass = 'rounded border border-wp-border bg-wp-surface px-2 py-1 text-sm';

/** Kinds in display order; identical permissions come last, collapsed (UIF §10). */
export const comparisonKinds = ['OnlyInA', 'OnlyInB', 'Different', 'Identical'] as const;

type Row = UserComparison['families'][number]['permissions'][number] & { family: string };

function Grants(props: { grants: GrantRecord[] }) {
  const scopeText = useScopeText();
  return (
    <ul className="text-xs text-wp-text-muted">
      {props.grants.map((grant, index) => (
        <li key={grant.id ?? String(index)}>{scopeText(grant.scope)}</li>
      ))}
    </ul>
  );
}

function Rows(props: { rows: Row[] }) {
  const text = usePermissionText();
  return (
    <table className="w-full text-sm">
      <tbody>
        {props.rows.map((row) => (
          <tr key={`${row.family}-${row.permission}`} data-testid={`compare-${row.permission}`}>
            <td className="w-1/3">
              <span className="text-xs text-wp-text-muted">{text.family(row.family)}</span>{' '}
              <span>{text.label(row.permission)}</span>
            </td>
            <td className="w-1/3">
              <Grants grants={row.a} />
            </td>
            <td className="w-1/3">
              <Grants grants={row.b} />
            </td>
          </tr>
        ))}
      </tbody>
    </table>
  );
}

/** Compares the rights of two users side by side, grouped: only in A, only in B, different, identical (collapsed). */
export function CompareUsers() {
  const t = useT('app');
  const copy = useRightsCopyApi();
  const users = useAllUsers().data ?? [];
  const [a, setA] = useState('');
  const [b, setB] = useState('');
  const comparison = useQuery({
    queryKey: ['users', 'compare', a, b],
    queryFn: () => copy.compare(a, b),
    enabled: a !== '' && b !== '' && a !== b,
  });
  const rows: Row[] = (comparison.data?.families ?? []).flatMap((family) =>
    family.permissions.map((permission) => ({ ...permission, family: family.family })),
  );
  const picker = (label: string, value: string, onChange: (value: string) => void) => (
    <label className="flex flex-1 flex-col gap-1 text-sm">
      {label}
      <select
        className={fieldClass}
        value={value}
        onChange={(event) => {
          onChange(event.target.value);
        }}
      >
        <option value="">{t('config.users.compare.pick')}</option>
        {users.map((user) => (
          <option key={user.id} value={user.id}>
            {user.displayName}
          </option>
        ))}
      </select>
    </label>
  );
  return (
    <div className="flex flex-col gap-3" data-testid="compare-users">
      <div className="flex gap-2">
        {picker(t('config.users.compare.a'), a, setA)}
        {picker(t('config.users.compare.b'), b, setB)}
      </div>
      {comparison.error === null ? null : <PageError error={comparison.error} />}
      {comparison.data === undefined
        ? null
        : comparisonKinds.map((kind) => {
            const group = rows.filter((row) => row.kind === kind);
            if (group.length === 0) {
              return null;
            }
            return (
              <details
                key={kind}
                open={kind !== 'Identical'}
                className="rounded border border-wp-border"
                data-testid={`compare-group-${kind}`}
              >
                <summary className="cursor-pointer px-2 py-1 font-medium">
                  {t(`config.users.compare.kinds.${kind}`, { count: group.length })}
                </summary>
                <Rows rows={group} />
              </details>
            );
          })}
      {comparison.data !== undefined && comparison.data.fields.length > 0 ? (
        <ul className="text-sm" data-testid="compare-fields">
          {comparison.data.fields.map((field) => (
            <li key={field.field}>
              {t('config.users.copy.fieldChange', {
                field: t(`config.users.copy.fields.${field.field}`),
                before: field.before ?? '—',
                after: field.after ?? '—',
              })}
            </li>
          ))}
        </ul>
      ) : null}
    </div>
  );
}
