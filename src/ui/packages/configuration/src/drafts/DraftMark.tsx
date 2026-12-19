import { useT } from '@watchpoint/i18n';
import type { ReactNode } from 'react';
import type { ObjectRef } from '../shared/configApi.ts';
import { useDraftMark } from './DraftProvider.tsx';

/**
 * The label of an object in grids and trees (UIF §5.1): a draft dot when the active draft creates or changes it,
 * struck through when the draft deletes it.
 */
export function DraftLabel(props: { objectRef: ObjectRef; children: ReactNode }) {
  const t = useT('app');
  const mark = useDraftMark(props.objectRef);
  if (mark === undefined) {
    return <span>{props.children}</span>;
  }
  if (mark === 'delete') {
    return (
      <s data-draft-mark="delete" title={t('config.drafts.mark.delete')}>
        {props.children}
      </s>
    );
  }
  return (
    <span data-draft-mark={mark} className="inline-flex items-center gap-1">
      <span
        role="img"
        aria-label={t(`config.drafts.mark.${mark}`)}
        data-testid="draft-dot"
        className="inline-block size-2 rounded-full bg-wp-state-warning-fg"
      />
      {props.children}
    </span>
  );
}
