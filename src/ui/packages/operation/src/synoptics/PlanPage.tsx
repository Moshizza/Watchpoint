import { useQuery } from '@tanstack/react-query';
import { useApiClient } from '@watchpoint/api-client/react';
import { useCulture, useT } from '@watchpoint/i18n';
import { useSynopticWatch } from '@watchpoint/live';
import { ErrorView } from '@watchpoint/ui';
import { useEffect, useMemo, useRef, useState } from 'react';
import { useParams } from 'react-router';
import { useTabs } from '../shell/tabs.tsx';
import { useErrorText } from '../shared/errors.ts';
import { NotFoundPage } from '../shared/NotFoundPage.tsx';
import { TabLink } from '../shell/TabLink.tsx';
import { pick, readPlan, type Plan } from './document.ts';
import { drawList, type DrawItem } from './drawList.ts';
import { createPictures } from './pictures.ts';
import { createPlanStage, type Background, type PlanStage, type View } from './stage.ts';
import type { Pyramid } from './tiles.ts';

/** `/synoptics/:id`: one plan. It follows the `synoptics` topic: read again when that says so, closed when it says so. */
export function PlanPage() {
  const { id = '' } = useParams();
  const t = useT('app');
  const api = useApiClient();
  const errorText = useErrorText();
  const watch = useSynopticWatch(id);
  const read = useQuery({
    // A new reading for every version, view and snapshot; nothing of an earlier one is shown meanwhile or kept.
    queryKey: ['synoptic', id, watch],
    queryFn: () => api.request('GET', `/api/v1/synoptics/${id}`) as Promise<{ version: number; document: unknown }>,
    enabled: watch.status === 'open',
    gcTime: 0,
    staleTime: Infinity,
  });
  const plan = useMemo(() => readPlan(read.data?.document), [read.data]);

  if (watch.status === 'closed') {
    return <NotFoundPage title={t('synoptics.closed')} />;
  }
  if (watch.status === 'open' && read.error !== null) {
    const error = errorText(read.error);
    return error.code === 'synoptics.document.not_found' ? (
      <NotFoundPage title={t('synoptics.closed')} />
    ) : (
      <ErrorView title={error.title} {...(error.traceId ? { traceId: error.traceId } : {})} />
    );
  }
  if (watch.status !== 'open' || read.data === undefined) {
    return (
      <p role="status" className="p-4">
        {t('synoptics.loading')}
      </p>
    );
  }
  return plan === undefined ? <ErrorView title={t('synoptics.unreadable')} /> : <PlanView plan={plan} />;
}

/** The theme's colours, read from the page so that the canvas follows the theme. */
function themeColour(element: Element) {
  const variables = { text: '--wp-text', muted: '--wp-text-muted', accent: '--wp-accent', surface: '--wp-surface' };
  return (role: keyof typeof variables) =>
    getComputedStyle(element).getPropertyValue(variables[role]).trim() || (role === 'surface' ? '#fff' : '#666');
}

/**
 * Where each plan of an open tab is seen from, so that reading it again does not jump back to the whole plan. Numbers
 * only, nothing of the content; per API client, that is per application.
 */
const views = new WeakMap<object, Map<string, View>>();

function viewsOf(owner: object): Map<string, View> {
  let of = views.get(owner);
  if (of === undefined) {
    of = new Map();
    views.set(owner, of);
  }
  return of;
}

function PlanView({ plan }: { plan: Plan }) {
  const t = useT('app');
  const api = useApiClient();
  const { culture } = useCulture();
  const host = useRef<HTMLDivElement>(null);
  const [stage, setStage] = useState<PlanStage>();
  const { activeId, tabs } = useTabs();
  const viewKey = `${activeId}:${plan.id}`;
  // Views of closed tabs go.
  useEffect(() => {
    const open = new Set(tabs.map((tab) => tab.id));
    for (const key of viewsOf(api).keys()) {
      if (!open.has(key.slice(0, key.indexOf(':')))) {
        viewsOf(api).delete(key);
      }
    }
  }, [api, tabs]);
  const items = useMemo(
    () =>
      drawList(
        plan,
        {
          culture,
          words: {
            deleted: t('synoptics.deleted'),
            unavailable: t('synoptics.unavailable'),
            broken: t('synoptics.broken'),
          },
        },
        (element, cause) => {
          console.warn(`synoptics: element ${element} of plan ${plan.id} cannot be drawn`, cause);
        },
      ),
    [plan, culture, t],
  );

  const tiled = plan.background?.kind === 'tiles' ? plan.background.file : undefined;
  const pyramid = useQuery({
    queryKey: ['synoptic-tiles', tiled],
    queryFn: () => api.request('GET', `/api/v1/synoptics/tiles/${tiled ?? ''}`) as Promise<Pyramid>,
    enabled: tiled !== undefined,
    gcTime: 0,
    staleTime: Infinity,
  });
  const background = useMemo((): Background | undefined => {
    const from = plan.background;
    if (from === undefined) {
      return undefined;
    }
    if (from.kind === 'tiles') {
      return pyramid.data === undefined
        ? undefined
        : { kind: 'tiles', file: from.file, pyramid: pyramid.data, opacity: from.opacity };
    }
    return { kind: 'picture', file: from.file, vector: from.kind === 'svg', opacity: from.opacity };
  }, [plan, pyramid.data]);

  useEffect(() => {
    const element = host.current;
    if (element === null) {
      return undefined;
    }
    const pictures = createPictures(api);
    const created = createPlanStage(element, {
      pictures,
      initial: viewsOf(api).get(viewKey),
      rtl: getComputedStyle(element).direction === 'rtl',
      colour: themeColour(element),
      onBroken: (broken, cause) => {
        console.warn(`synoptics: element ${broken} cannot be drawn`, cause);
      },
    });
    const sized = new ResizeObserver(() => {
      created.resize(element.clientWidth, element.clientHeight);
    });
    sized.observe(element);
    // The canvas has its own colours: drawn again when the theme changes.
    const themed = new MutationObserver(() => {
      created.redraw();
    });
    themed.observe(document.documentElement, { attributes: true, attributeFilter: ['data-theme', 'style', 'class'] });
    setStage(created);
    return () => {
      const seen = created.view();
      if (seen !== undefined) {
        viewsOf(api).set(viewKey, seen);
      }
      sized.disconnect();
      themed.disconnect();
      created.destroy();
      pictures.close();
      setStage(undefined);
    };
  }, [api, culture, viewKey]);

  useEffect(() => {
    stage?.show({
      width: plan.width,
      height: plan.height,
      items,
      background,
      symbolsFrom: plan.symbolsFrom,
      labelsFrom: plan.labelsFrom,
    });
  }, [stage, plan, items, background]);

  const name = pick(plan.name, culture);
  const button = 'rounded border border-wp-border px-2 py-1';
  return (
    <section className="flex h-full min-h-0 flex-col gap-2 p-2" aria-labelledby="plan-title">
      <header className="flex flex-wrap items-center gap-2">
        <h1 id="plan-title" className="text-lg font-semibold">
          {name}
        </h1>
        {plan.backgroundMissing ? <span role="status">{t('synoptics.backgroundMissing')}</span> : null}
        <span className="ms-auto flex gap-1">
          <button
            type="button"
            className={button}
            onClick={() => stage?.zoomBy(1.25)}
            aria-label={t('synoptics.zoomIn')}
          >
            +
          </button>
          <button
            type="button"
            className={button}
            onClick={() => stage?.zoomBy(0.8)}
            aria-label={t('synoptics.zoomOut')}
          >
            −
          </button>
          <button type="button" className={button} onClick={() => stage?.fit()}>
            {t('synoptics.fit')}
          </button>
        </span>
      </header>
      <div className="flex min-h-0 flex-1 gap-2">
        {/* The drawing is a picture to a screen reader; the list beside it says the same, from the same draw list. */}
        <div
          ref={host}
          role="img"
          aria-label={t('synoptics.drawing', { name })}
          className="min-h-0 min-w-0 flex-1 overflow-hidden"
          dir="ltr"
        />
        <ElementList items={items} />
      </div>
    </section>
  );
}

function ElementList({ items }: { items: readonly DrawItem[] }) {
  const t = useT('app');
  // Decoration without a text of its own says nothing to read.
  const listed = items.filter((i) => i.type === 'device' || i.label !== '');
  return (
    <nav aria-label={t('synoptics.elements')} className="w-56 shrink-0 overflow-auto border-s border-wp-border ps-2">
      <ul>
        {listed.map((item) => (
          <li key={item.id}>
            {item.type !== 'device' || item.device === undefined ? (
              item.label
            ) : (
              <TabLink to={`/devices/${item.device}`} className="text-wp-accent hover:underline">
                {t('synoptics.deviceUnknown', { name: item.label || t('synoptics.device') })}
              </TabLink>
            )}
          </li>
        ))}
      </ul>
    </nav>
  );
}
