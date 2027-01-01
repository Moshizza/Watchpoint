import { useQueryClient } from '@tanstack/react-query';
import { useCulture, useT } from '@watchpoint/i18n';
import { TabLink, useTabs } from '@watchpoint/operation';
import { Button, ConfirmDialog, Message } from '@watchpoint/ui';
import { CircleX, TriangleAlert } from 'lucide-react';
import { useState } from 'react';
import { nameText, type Draft } from '../shared/configApi.ts';
import { PageError } from '../shared/ConfigPage.tsx';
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
    <ul data-testid="config-notices" className="flex flex-col gap-1 text-sm">
      {notices.map((notice) => (
        <li key={notice.id}>
          <Message
            tone={notice.tone === 'error' ? 'error' : 'info'}
            onClose={() => {
              dismiss(notice.id);
            }}
          >
            <span>
              {notice.link === undefined ? (
                t(notice.key, notice.args)
              ) : (
                <TabLink to={notice.link} className="underline">
                  {t(notice.key, notice.args)}
                </TabLink>
              )}
            </span>
          </Message>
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
      className="flex flex-wrap items-center gap-2 rounded-lg bg-wp-frame px-3 py-2 text-sm shadow ring-1 ring-wp-frame-border"
    >
      <span className="font-semibold">{nameText(draft.name, culture)}</span>
      <span data-testid="draft-entries">{t('config.drafts.entries', { count: shown.entries })}</span>
      <Button
        variant="quiet"
        size="sm"
        icon={shown.errors > 0 && <CircleX aria-hidden="true" />}
        data-testid="draft-errors"
        aria-pressed={problemsOpen}
        onClick={() => {
          setProblemsOpen(!problemsOpen);
        }}
      >
        {t('config.drafts.errors', { count: shown.errors })}
      </Button>
      <Button
        variant="quiet"
        size="sm"
        icon={shown.warnings > 0 && <TriangleAlert aria-hidden="true" />}
        data-testid="draft-warnings"
        aria-pressed={problemsOpen}
        onClick={() => {
          setProblemsOpen(!problemsOpen);
        }}
      >
        {t('config.drafts.warnings', { count: shown.warnings })}
      </Button>
      <span className="flex flex-1 justify-end gap-2">
        <Button
          size="sm"
          onClick={() => {
            navigate(draftRoute(draft.id));
          }}
        >
          {t('config.drafts.diff')}
        </Button>
        <Button size="sm" onClick={() => void validate()}>
          {t('config.drafts.validate')}
        </Button>
        <Button
          size="sm"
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
        </Button>
        <Button
          size="sm"
          onClick={() => {
            setDiscarding(true);
          }}
        >
          {t('config.drafts.discard')}
        </Button>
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
    <div data-testid="config-footer" className="flex shrink-0 flex-col gap-2">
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
