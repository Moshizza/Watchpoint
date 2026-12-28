import { useCulture, useT } from '@watchpoint/i18n';
import { TabLink, useOperation, useTabs } from '@watchpoint/operation';
import { pick } from '@watchpoint/operation/synoptics';
import { ConfirmDialog } from '@watchpoint/ui';
import { useState } from 'react';
import { DraftLabel } from '../drafts/DraftMark.tsx';
import { useDrafts } from '../drafts/DraftProvider.tsx';
import { saveFile } from '../registry/ImportExportDialog.tsx';
import { useLocationPaths, useLocationRecords } from '../registry/queries.ts';
import { registryApi } from '../registry/registryApi.ts';
import { ConfigPage, PageError } from '../shared/ConfigPage.tsx';
import { buttonClass } from '../shared/Dialog.tsx';
import { usePermission } from '../shared/usePermission.ts';
import { copyName, setPlan, type PlanSettings } from './commands.ts';
import { openDocument, type PlanDocument } from './document.ts';
import { PlanDialog } from './PlanDialog.tsx';
import { planRoute, useDraftPlans, usePlans, type PlanSummary } from './planApi.ts';
import { createPlan, deletePlan, planType, readPlanIn } from './planStore.ts';
import { childrenOfPlace, planOf, sizeOf, type Template } from './templates.ts';

/** `/config/synoptics`: the plans of the site and of the active draft (spec SYN §9.1). */
export function PlansConfigPage() {
  const t = useT('app');
  const { culture } = useCulture();
  const { api: client } = useOperation();
  const { api, draft, update } = useDrafts();
  const { navigate } = useTabs();
  const published = usePlans();
  const drafted = useDraftPlans();
  const paths = useLocationPaths();
  const locations = useLocationRecords().data;
  const canEdit = usePermission('config.synoptics.edit').allowed;
  const [making, setMaking] = useState<{ copy?: PlanSummary } | undefined>(undefined);
  const [deleting, setDeleting] = useState<PlanSummary | undefined>(undefined);
  const [chosen, setChosen] = useState<ReadonlySet<string>>(new Set());
  const [error, setError] = useState<unknown>(undefined);
  const [busy, setBusy] = useState(false);

  // What the draft says of a plan is newer than what is published.
  const plans = new Map((published.data ?? []).map((plan) => [plan.id, plan]));
  const isPublished = new Set(plans.keys());
  (draft === undefined ? [] : (drafted.data ?? [])).forEach((plan) => plans.set(plan.id, plan));
  const nameOf = (plan: PlanSummary) => pick(plan.name, culture) || plan.id;
  const rows = [...plans.values()].sort((a, b) => nameOf(a).localeCompare(nameOf(b), culture));
  const exported = rows.filter((plan) => chosen.has(plan.id) && isPublished.has(plan.id));
  const isDeleted = (plan: PlanSummary) =>
    draft?.entries.some((e) => e.ref.type === planType && e.ref.id === plan.id && e.operation === 'delete') === true;

  const attempt = async (action: () => Promise<void>) => {
    setBusy(true);
    try {
      setError(undefined);
      await action();
    } catch (failure) {
      setError(failure);
    } finally {
      setBusy(false);
    }
  };

  /** Puts a new plan into the draft and opens it. */
  const make = async (settings: PlanSettings, copy: PlanSummary | undefined, template: Template) => {
    if (draft === undefined) {
      return;
    }
    const id = crypto.randomUUID();
    let document: PlanDocument;
    if (copy === undefined) {
      document = planOf(template, settings, {
        id,
        layerName: { en: 'Plan', fr: 'Plan', ar: 'المخطط' },
        children: childrenOfPlace(locations ?? [], settings.location),
      });
    } else {
      // The whole document is given through the draft only.
      const original = openDocument((await readPlanIn(api, draft.id, { type: planType, id: copy.id })).content);
      if (original === undefined) {
        throw new Error('the plan cannot be read');
      }
      const { width, height } = original.canvas;
      document = { ...setPlan({ ...settings, width, height })(original), id };
    }
    update(await createPlan(api, draft.id, document));
    setMaking(undefined);
    navigate(planRoute(id));
  };

  return (
    <ConfigPage
      path="/config/synoptics"
      title={t('config.sections.synoptics')}
      error={published.error}
      toolbar={
        <>
          <button
            type="button"
            className={buttonClass}
            disabled={exported.length === 0 || busy}
            onClick={() =>
              void attempt(async () => {
                const refs = exported.map((plan) => ({ type: planType, id: plan.id }));
                const answer = await registryApi(client).exportBundle(refs, false);
                saveFile(answer.blob, answer.fileName ?? 'watchpoint-plans.zip');
              })
            }
          >
            {t('config.synoptics.export', { count: exported.length })}
          </button>
          {canEdit ? (
            <button
              type="button"
              className={buttonClass}
              disabled={draft === undefined}
              onClick={() => {
                setMaking({});
              }}
            >
              {t('config.synoptics.new')}
            </button>
          ) : null}
        </>
      }
    >
      {canEdit && draft === undefined ? (
        <p className="text-sm text-wp-text-muted">{t('config.editor.needsDraft')}</p>
      ) : null}
      {error === undefined ? null : <PageError error={error} />}
      {drafted.error === null ? null : <PageError error={drafted.error} />}
      {published.isPending ? <p role="status">{t('config.synoptics.loading')}</p> : null}
      {published.isSuccess && rows.length === 0 ? <p>{t('config.synoptics.none')}</p> : null}
      {rows.length === 0 ? null : (
        <table className="text-start text-sm" data-testid="plans">
          <thead>
            <tr>
              <th scope="col" className="p-1">
                <span className="sr-only">{t('config.synoptics.choose')}</span>
              </th>
              {(['name', 'kind', 'location'] as const).map((column) => (
                <th key={column} scope="col" className="p-1 text-start">
                  {t(`config.synoptics.${column}`)}
                </th>
              ))}
              <th scope="col" />
            </tr>
          </thead>
          <tbody>
            {rows.map((plan) => (
              <tr key={plan.id} className="border-t border-wp-border" data-testid={`plan-${plan.id}`}>
                <td className="p-1">
                  <input
                    type="checkbox"
                    aria-label={t('config.synoptics.chooseOne', { name: nameOf(plan) })}
                    disabled={!isPublished.has(plan.id)}
                    checked={chosen.has(plan.id)}
                    onChange={(event) => {
                      const next = new Set(chosen);
                      if (event.target.checked) {
                        next.add(plan.id);
                      } else {
                        next.delete(plan.id);
                      }
                      setChosen(next);
                    }}
                  />
                </td>
                <td className="p-1">
                  <TabLink to={planRoute(plan.id)} className="underline">
                    <DraftLabel objectRef={{ type: planType, id: plan.id }}>{nameOf(plan)}</DraftLabel>
                  </TabLink>
                </td>
                <td className="p-1">{t(`config.synoptics.kinds.${plan.kind}`)}</td>
                <td className="p-1">{plan.location == null ? '' : (paths.get(plan.location) ?? '')}</td>
                <td className="flex gap-1 p-1">
                  {canEdit ? (
                    <>
                      <button
                        type="button"
                        className={buttonClass}
                        disabled={draft === undefined || busy || isDeleted(plan)}
                        aria-label={t('config.synoptics.copyOf', { name: nameOf(plan) })}
                        onClick={() => {
                          setMaking({ copy: plan });
                        }}
                      >
                        {t('config.synoptics.copy')}
                      </button>
                      <button
                        type="button"
                        className={buttonClass}
                        disabled={draft === undefined || busy || isDeleted(plan)}
                        aria-label={t('config.synoptics.deleteOf', { name: nameOf(plan) })}
                        onClick={() => {
                          setDeleting(plan);
                        }}
                      >
                        {t('config.editor.delete')}
                      </button>
                    </>
                  ) : null}
                </td>
              </tr>
            ))}
          </tbody>
        </table>
      )}
      {making === undefined ? null : (
        <PlanDialog
          title={t(making.copy === undefined ? 'config.synoptics.new' : 'config.synoptics.copyTitle')}
          confirm={t('config.synoptics.create')}
          initial={
            making.copy === undefined
              ? { name: {}, location: undefined, ...sizeOf('blank') }
              : {
                  name: copyName(making.copy.name, (name) => t('config.synoptics.copyName', { name })),
                  location: making.copy.location ?? undefined,
                  ...sizeOf('blank'),
                }
          }
          sized={making.copy === undefined}
          templated={making.copy === undefined}
          onConfirm={(settings, template) => make(settings, making.copy, template)}
          onClose={() => {
            setMaking(undefined);
          }}
        />
      )}
      <ConfirmDialog
        open={deleting !== undefined}
        onOpenChange={(open) => {
          if (!open) {
            setDeleting(undefined);
          }
        }}
        onConfirm={() => {
          const plan = deleting;
          setDeleting(undefined);
          if (plan === undefined || draft === undefined) {
            return;
          }
          void attempt(async () => {
            update(await deletePlan(api, draft.id, plan.id));
          });
        }}
        title={t('config.synoptics.deleteTitle')}
        description={t('config.synoptics.deleteText', { name: deleting === undefined ? '' : nameOf(deleting) })}
        confirmLabel={t('config.editor.delete')}
        isDestructive
      />
    </ConfigPage>
  );
}
