import { useQueryClient } from '@tanstack/react-query';
import { useCulture, useT } from '@watchpoint/i18n';
import { TabLink, useTabs } from '@watchpoint/operation';
import { ConfirmDialog } from '@watchpoint/ui';
import { useState } from 'react';
import { nameText, type Draft } from '../shared/configApi.ts';
import { PageError } from '../shared/ConfigPage.tsx';
import { buttonClass } from '../shared/Dialog.tsx';
import { ValidationPanel } from '../validation/ValidationPanel.tsx';
import { draftsListKey } from './DraftPicker.tsx';
import { useDrafts } from './DraftProvider.tsx';
import { PublishDialog } from './PublishDialog.tsx';

/** Route of a draft's page (its diff). */
export const draftRoute = (id: string) => `/config/drafts/${id}`;

/** The notices of the configuration side (awaiting approval, validation started…), each with its link. */
export function ConfigNotices() {
  const t = useT('app');
  const { notices, dismiss } = useDrafts();
  if (notices.length === 0) {
    return null;
  }
  return (
    <ul data-testid="config-notices" className="flex flex-col gap-1 px-2 text-sm">
      {notices.map((notice) => (
        <li
          key={notice.id}
          role="status"
          className={`flex items-center gap-2 rounded border border-wp-border px-2 py-1 ${notice.tone === 'error' ? 'text-wp-state-alarm-fg' : ''}`}
        >
          <span className="flex-1">
            {notice.link === undefined ? (
              t(notice.key, notice.args)
            ) : (
              <TabLink to={notice.link}>{t(notice.key, notice.args)}</TabLink>
            )}
          </span>
          <button
            type="button"
            aria-label={t('dialog.close')}
            onClick={() => {
              dismiss(notice.id);
            }}
          >
            ×
          </button>
        </li>
      ))}
    </ul>
  );
}

/**
 * The bar under the configuration pages while a draft is active (UIF §5.2): name, entry and problem counts (live
 * through the `drafts` topic), Diff, Validate, Publish… and Discard.
 */
export function DraftBar(props: { draft: Draft; onPublish: () => void }) {
  const t = useT('app');
  const { culture } = useCulture();
  const { api, counts, select, update, settle, notify, problemsOpen, setProblemsOpen } = useDrafts();
  const { navigate } = useTabs();
  const queryClient = useQueryClient();
  const [discarding, setDiscarding] = useState(false);
  const [error, setError] = useState<unknown>(undefined);
  const { draft } = props;
  const shown = counts ?? { entries: draft.entries.length, errors: draft.errors, warnings: draft.warnings };

  const run = async (action: () => Promise<void>) => {
    try {
      setError(undefined);
      await action();
    } catch (failure) {
      setError(failure);
    }
  };
  const validate = () =>
    run(async () => {
      if (!(await settle())) {
        return;
      }
      const answer = await api.validate(draft.id);
      if (answer.status === 202) {
        // A long validation runs as a job; its result comes through the `drafts` topic.
        notify({ key: 'config.drafts.validating' });
      } else {
        update(answer.body as Draft);
      }
    });
  const discard = () =>
    run(async () => {
      // What is not saved goes with the draft: afterwards no editor asks where to put it.
      await settle();
      await api.discardDraft(draft.id);
      select(undefined);
      await queryClient.invalidateQueries({ queryKey: draftsListKey });
    });

  return (
    <div
      role="region"
      aria-label={t('config.drafts.bar')}
      data-testid="draft-bar"
      className="flex flex-wrap items-center gap-2 border-t border-wp-border bg-wp-surface px-2 py-1 text-sm"
    >
      <span className="font-medium">{nameText(draft.name, culture)}</span>
      <span data-testid="draft-entries">{t('config.drafts.entries', { count: shown.entries })}</span>
      <button
        type="button"
        data-testid="draft-errors"
        aria-pressed={problemsOpen}
        onClick={() => {
          setProblemsOpen(!problemsOpen);
        }}
        className={shown.errors > 0 ? 'text-wp-state-alarm-fg' : ''}
      >
        {t('config.drafts.errors', { count: shown.errors })}
      </button>
      <button
        type="button"
        data-testid="draft-warnings"
        aria-pressed={problemsOpen}
        onClick={() => {
          setProblemsOpen(!problemsOpen);
        }}
      >
        {t('config.drafts.warnings', { count: shown.warnings })}
      </button>
      <span className="flex flex-1 justify-end gap-2">
        <button
          type="button"
          className={buttonClass}
          onClick={() => {
            navigate(draftRoute(draft.id));
          }}
        >
          {t('config.drafts.diff')}
        </button>
        <button type="button" className={buttonClass} onClick={() => void validate()}>
          {t('config.drafts.validate')}
        </button>
        <button
          type="button"
          className={buttonClass}
          onClick={() =>
            void run(async () => {
              if (await settle()) {
                props.onPublish();
              }
            })
          }
          disabled={draft.status !== 'open'}
        >
          {t('config.drafts.publish')}
        </button>
        <button
          type="button"
          className={buttonClass}
          onClick={() => {
            setDiscarding(true);
          }}
        >
          {t('config.drafts.discard')}
        </button>
      </span>
      {error === undefined ? null : (
        <div className="w-full">
          <PageError error={error} />
        </div>
      )}
      <ConfirmDialog
        open={discarding}
        onOpenChange={setDiscarding}
        onConfirm={() => void discard()}
        title={t('config.drafts.discardTitle')}
        description={t('config.drafts.discardText', { name: nameText(draft.name, culture) })}
        confirmLabel={t('config.drafts.discard')}
        isDestructive
      />
    </div>
  );
}

/** The configuration side's footer (shell side `footer`): notices, the Problems panel and the draft bar. */
export function ConfigFooter() {
  const { draft, problemsOpen } = useDrafts();
  const [publishing, setPublishing] = useState<Draft | undefined>(undefined);
  return (
    <div data-testid="config-footer" className="sticky bottom-0 z-10 flex flex-col bg-wp-bg">
      <ConfigNotices />
      {draft !== undefined && problemsOpen ? <ValidationPanel draft={draft} /> : null}
      {draft === undefined ? null : (
        <DraftBar
          draft={draft}
          onPublish={() => {
            setPublishing(draft);
          }}
        />
      )}
      {publishing === undefined ? null : (
        <PublishDialog
          draft={draft?.id === publishing.id ? draft : publishing}
          onClose={() => {
            setPublishing(undefined);
          }}
        />
      )}
    </div>
  );
}
