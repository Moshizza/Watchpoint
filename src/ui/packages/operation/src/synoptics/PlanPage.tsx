import { useQueries, useQuery } from '@tanstack/react-query';
import { useApiClient, useApiQuery } from '@watchpoint/api-client/react';
import { useCulture, useT } from '@watchpoint/i18n';
import {
  DeviceStateProvider,
  createDeviceStateManager,
  useAggregates,
  useDeviceStates,
  useLiveClient,
  useSynopticWatch,
  type DeviceStateView,
} from '@watchpoint/live';
import { ErrorView, StateBadge } from '@watchpoint/ui';
import { memo, useCallback, useEffect, useMemo, useRef, useState, type ReactNode } from 'react';
import { useParams, useSearchParams } from 'react-router';
import { useTabs } from '../shell/tabs.tsx';
import { useErrorText } from '../shared/errors.ts';
import { NotFoundPage } from '../shared/NotFoundPage.tsx';
import { toBadgeState } from '../shared/states.ts';
import type { TypeDefinition } from '../shared/typeInfo.ts';
import { useLiveStale } from '../shell/useLiveStatus.ts';
import { pick, readPlan, type Plan } from './document.ts';
import { drawList, type DrawItem } from './drawList.ts';
import { createPictures } from './pictures.ts';
import { createPlanStage, type Background, type PlanStage, type View } from './stage.ts';
import { createDrawSchedule } from './drawRate.ts';
import { createEvaluator } from './expressions.ts';
import { looksOf, type LiveLook } from './looks.ts';
import type { Pyramid } from './tiles.ts';
import type { Action } from './actions.ts';
import { inReadingOrder, moveByKey } from './keyboard.ts';
import { PlanMenu, type MenuAt } from './PlanMenu.tsx';
import { PlanSearch } from './PlanSearch.tsx';
import { PlanPopover } from './PlanPopover.tsx';
import { useOperation } from '../app/context.tsx';
import { Breadcrumbs } from './Breadcrumbs.tsx';
import { FollowAlarms } from './FollowAlarms.tsx';
import { mayOpen } from './widgets.ts';
import { Widgets } from './Widgets.tsx';
import { useTrends } from './trends.ts';
import { place, trendsIn, wantedIn, type Wanted } from './visible.ts';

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
  return plan === undefined ? (
    <ErrorView title={t('synoptics.unreadable')} />
  ) : (
    <PlanStates>
      <PlanView plan={plan} />
    </PlanStates>
  );
}

/** The device states of a plan: asked for 200 ms after the view stops changing (spec SYN §7.2). */
function PlanStates({ children }: { children: ReactNode }) {
  const live = useLiveClient();
  const manager = useMemo(
    () => createDeviceStateManager({ client: live, debounceMs: 200, requestFrame: createDrawSchedule() }),
    [live],
  );
  return <DeviceStateProvider manager={manager}>{children}</DeviceStateProvider>;
}

const hasExpression = (item: DrawItem) =>
  JSON.stringify([item.appearance ?? null, item.visibleWhen ?? null]).includes('"expression"');

/** How often conditions that may depend on the time are said again. */
const clockMs = 10_000;

/** The evaluators of the elements that have expressions: their devices' types are read for it. */
function useExpressions(items: readonly DrawItem[], devices: ReadonlyMap<string, DeviceStateView>) {
  const api = useApiClient();
  const evaluate = useMemo(() => createEvaluator(), []);
  const asking = useMemo(() => items.filter(hasExpression), [items]);
  const types = [
    ...new Set(
      asking.flatMap((i) => {
        const device = devices.get(i.device ?? '');
        return device === undefined ? [] : [`${device.typeId}/versions/${device.typeVersion}`];
      }),
    ),
  ];
  const definitions = useQueries({
    queries: types.map((path) => ({
      queryKey: ['type', path],
      queryFn: () => api.request('GET', `/api/v1/types/${path}`) as Promise<TypeDefinition>,
      staleTime: Infinity,
    })),
    combine: (results) =>
      new Map(results.flatMap((r) => (r.data === undefined ? [] : [[r.data.ref.id, r.data] as const]))),
  });
  const site = useQuery({
    queryKey: ['site'],
    queryFn: () => api.request('GET', '/api/v1/site') as Promise<{ defaultTimezone?: string }>,
    enabled: asking.length > 0,
    staleTime: Infinity,
  });
  const [now, setNow] = useState(() => Date.now());
  useEffect(() => {
    if (asking.length === 0) {
      return undefined;
    }
    const timer = setInterval(() => {
      setNow(Date.now());
    }, clockMs);
    return () => {
      clearInterval(timer);
    };
  }, [asking.length]);
  const siteTimeZone = site.data?.defaultTimezone ?? 'UTC';
  return useCallback(
    (item: DrawItem) => {
      const device = devices.get(item.device ?? '');
      return evaluate({ device, type: definitions.get(device?.typeId ?? ''), now, siteTimeZone });
    },
    [evaluate, devices, definitions, now, siteTimeZone],
  );
}

/** The colour of a state: `normalActive` is `--wp-state-normal-active`. */
function stateColour(element: Element) {
  return (state: string) =>
    getComputedStyle(element)
      .getPropertyValue(`--wp-state-${state.replace(/[A-Z]/g, (c) => `-${c.toLowerCase()}`)}`)
      .trim() || '#888';
}

/** The theme's colours, read from the page so that the canvas follows the theme. */
function themeColour(element: Element) {
  const variables = { text: '--wp-text', muted: '--wp-text-muted', accent: '--wp-prio-low', surface: '--wp-surface' };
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

  // What is in view is what is followed.
  const placed = useMemo(() => place(items), [items]);
  // A plan that is followed as a whole is followed from the start, before the canvas has its place.
  const [wanted, setWanted] = useState<Wanted>(() =>
    wantedIn(placed, { left: 0, top: 0, right: 0, bottom: 0 }, 0, plan.symbolsFrom),
  );
  const onView = useRef<() => void>(() => undefined);
  const activate = useRef<(item: DrawItem, double: boolean) => void>(() => undefined);
  const [shownCard, setShownCard] = useState<Extract<Action, { kind: 'device' | 'command' | 'group' }>>();
  const [placeAnswer, setPlaceAnswer] = useState<
    'synoptics.noPlanThere' | 'synoptics.placeNotRead' | 'synoptics.webNotAllowed'
  >();
  /** Counts the clicks: an answer that comes after another one is not acted on. */
  const clicks = useRef(0);
  const { navigate } = useTabs();
  // Read before a click: a window opens only in the click itself.
  const listedLinks = useApiQuery<{ links: string[] }>('/api/v1/synoptics/web-addresses', undefined, {
    enabled: items.some((i) => i.action?.kind === 'web'),
  });
  const addresses = useRef<readonly string[]>([]);
  useEffect(() => {
    addresses.current = listedLinks.data?.links ?? [];
  }, [listedLinks.data]);
  const [menu, setMenu] = useState<MenuAt>();
  const [searching, setSearching] = useState(false);
  const { extensions } = useOperation();
  // A deep link (spec SYN §8): `?focus=<device>&zoom=`.
  const [params] = useSearchParams();
  const focus = params.get('focus');
  const zoom = Number(params.get('zoom') ?? 0);
  const focused = useRef<string>(undefined);
  const [notHere, setNotHere] = useState(false);
  /** Centres the element of a device and lets it pulse; says so when the plan has none. */
  const showDevice = useCallback(
    (device: string, scale?: number) => {
      const item = items.find((i) => i.device === device) ?? items.find((i) => i.members.includes(device));
      setNotHere(item === undefined);
      if (item !== undefined) {
        stage?.reveal(item.id, scale);
      }
    },
    [items, stage],
  );
  const follow = useCallback(
    (device: string) => {
      if (items.some((i) => i.device === device || i.members.includes(device))) {
        showDevice(device);
      } else {
        navigate(`/synoptics/show/${device}`);
      }
    },
    [items, showDevice, navigate],
  );
  const frame = useRef<HTMLDivElement>(null);
  const section = useRef<HTMLElement>(null);
  useEffect(() => {
    // The search of the plan only while the plan has the focus; elsewhere the key is the browser's.
    const element = section.current;
    const find = (event: KeyboardEvent) => {
      if ((event.ctrlKey || event.metaKey) && event.key.toLowerCase() === 'f') {
        event.preventDefault();
        setSearching(true);
      }
    };
    element?.addEventListener('keydown', find);
    return () => {
      element?.removeEventListener('keydown', find);
    };
  }, []);
  /** The menu of a device's row: at the row, within the frame of the drawing and the list. */
  const rowMenu = useCallback((device: string, row: Element) => {
    const at = row.getBoundingClientRect();
    const origin = frame.current?.getBoundingClientRect();
    setMenu({ device, x: at.left - (origin?.left ?? 0), y: at.bottom - (origin?.top ?? 0) });
  }, []);
  /** The plan of a place, or of the nearest one above; an answer overtaken by another click does nothing. */
  const goTo = useCallback(
    (location: string) => {
      clicks.current += 1;
      const click = clicks.current;
      setPlaceAnswer(undefined);
      void (
        api.request('GET', `/api/v1/synoptics/for-location/${location}`) as Promise<{
          items: readonly { id: string }[];
        }>
      )
        .then(({ items: plans }) => {
          const [first] = plans;
          if (click !== clicks.current) {
            return;
          }
          if (first === undefined) {
            setPlaceAnswer('synoptics.noPlanThere');
          } else {
            navigate(`/synoptics/${first.id}`);
          }
        })
        .catch(() => {
          if (click === clicks.current) {
            setPlaceAnswer('synoptics.placeNotRead');
          }
        });
    },
    [api, navigate],
  );
  /** A click on an element of the drawing, or its button in the list (spec SYN §7.3). */
  const act = useCallback(
    (item: DrawItem, double: boolean) => {
      const action = item.action;
      if (action === undefined) {
        return;
      }
      clicks.current += 1;
      setPlaceAnswer(undefined);
      if (action.kind === 'device' && (double || action.open === 'page')) {
        navigate(`/devices/${action.device}`);
      } else if (action.kind === 'web') {
        // Opened outside, without a way back to us; the shell asks before it hands an address to the browser.
        if (mayOpen(action.url, addresses.current)) {
          window.open(action.url, '_blank', 'noopener,noreferrer');
        } else {
          setPlaceAnswer('synoptics.webNotAllowed');
        }
      } else if (action.kind === 'device' || action.kind === 'command' || action.kind === 'group') {
        setShownCard(action);
      } else if (action.kind === 'plan') {
        navigate(`/synoptics/${action.plan}`);
      } else {
        goTo(action.location);
      }
    },
    [goTo, navigate],
  );
  useEffect(() => {
    activate.current = act;
  }, [act]);
  const stale = useLiveStale();
  const devices = useDeviceStates(wanted.devices);
  const followed = useMemo(() => new Set(wanted.devices), [wanted.devices]);
  // The places of the counters are followed with those of the zones.
  const scopes = useMemo(
    () =>
      [
        ...new Set([
          ...wanted.locations,
          ...items.flatMap((i) => (i.widget?.kind === 'counters' ? [i.widget.location] : [])),
        ]),
      ].map((id) => ({ kind: 'location', id })),
    [wanted.locations, items],
  );
  const aggregates = useAggregates(scopes);
  const { trends, ranges, show: showTrends } = useTrends(items, devices, !stale);
  const evaluatorFor = useExpressions(items, devices);
  const looks = useMemo(
    () =>
      looksOf(
        items,
        {
          devices,
          counts: new Map([...aggregates.values()].map((c) => [c.scopeId, c])),
          connected: !stale,
          trends,
          culture,
          counted: (state, count) => t(state === 'alarm' ? 'synoptics.alarms' : 'synoptics.faults', { count }),
        },
        evaluatorFor,
      ),
    [items, devices, aggregates, stale, trends, culture, evaluatorFor, t],
  );

  useEffect(() => {
    const element = host.current;
    if (element === null) {
      return undefined;
    }
    const pictures = createPictures(api, undefined, (name) => getComputedStyle(element).getPropertyValue(name).trim());
    const created = createPlanStage(element, {
      pictures,
      onActivate: (item, double) => {
        activate.current(item, double);
      },
      onMenu: (item, at) => {
        if (item.device !== undefined) {
          setMenu({ device: item.device, ...at });
        }
      },
      initial: viewsOf(api).get(viewKey),
      stateColour: stateColour(element),
      reducedMotion: window.matchMedia('(prefers-reduced-motion: reduce)').matches,
      onView: () => {
        onView.current();
      },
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

  useEffect(() => {
    onView.current = () => {
      if (stage === undefined) {
        return;
      }
      // Before the plan has its place there is no view; a plan that is followed as a whole needs none.
      const seen = stage.view() ?? { x: 0, y: 0, scale: 0 };
      const scale = seen.scale === 0 ? 1 : seen.scale;
      const box = {
        left: -seen.x / scale,
        top: -seen.y / scale,
        right: (stage.konva.width() - seen.x) / scale,
        bottom: (stage.konva.height() - seen.y) / scale,
      };
      const next = wantedIn(placed, box, seen.scale, plan.symbolsFrom);
      showTrends(trendsIn(placed, box, scale), new Set(next.devices));
      // Once the plan has its place; once per link.
      if (focus !== null && stage.view() !== undefined && focused.current !== focus && items.length > 0) {
        focused.current = focus;
        showDevice(focus, zoom > 0 ? zoom : undefined);
      }
      setWanted((was) => (JSON.stringify(was) === JSON.stringify(next) ? was : next));
    };
    onView.current();
  }, [stage, placed, plan.symbolsFrom, showTrends, focus, zoom, items, showDevice]);

  useEffect(() => {
    // The drawing takes the keys that zoom and move it.
    const element = host.current;
    if (element === null || stage === undefined) {
      return undefined;
    }
    element.tabIndex = 0;
    const move = (event: KeyboardEvent) => {
      if (!event.ctrlKey && !event.metaKey && moveByKey(event.key, stage)) {
        event.preventDefault();
      }
    };
    element.addEventListener('keydown', move);
    return () => {
      element.removeEventListener('keydown', move);
    };
  }, [stage]);

  useEffect(() => {
    stage?.apply(looks);
  }, [stage, looks]);

  const name = pick(plan.name, culture);
  const button = 'rounded border border-wp-border px-2 py-1';
  return (
    <section className="flex h-full min-h-0 flex-col gap-2 p-2" aria-labelledby="plan-title" ref={section}>
      <header className="flex flex-wrap items-center gap-2">
        <h1 id="plan-title" className="text-lg font-semibold">
          {name}
        </h1>
        {plan.location === undefined ? null : (
          <Breadcrumbs
            location={plan.location}
            onPlace={(location) => {
              goTo(location);
            }}
          />
        )}
        {notHere ? <span role="status">{t('synoptics.notOnPlan')}</span> : null}
        {extensions.some((e) => e.id === 'alarms') ? <FollowAlarms onFollow={follow} /> : null}
        {plan.backgroundMissing ? <span role="status">{t('synoptics.backgroundMissing')}</span> : null}
        {wanted.tooMany ? <span role="status">{t('synoptics.zoomForDevices')}</span> : null}
        {placeAnswer === undefined ? null : <span role="status">{t(placeAnswer)}</span>}
        <span className="ms-auto flex gap-1">
          {searching ? (
            <PlanSearch
              entries={items.flatMap((item) => {
                const name = item.label || (devices.get(item.device ?? '')?.displayName ?? '');
                return name === '' || looks.get(item.id)?.visible === false ? [] : [{ id: item.id, name }];
              })}
              onChoose={(id) => {
                setSearching(false);
                stage?.reveal(id);
              }}
              onClose={() => {
                setSearching(false);
              }}
            />
          ) : (
            <button type="button" className={button} onClick={() => setSearching(true)}>
              {t('synoptics.search')}
            </button>
          )}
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
      <div ref={frame} className="relative flex min-h-0 flex-1 gap-2">
        {menu === undefined ? null : (
          <PlanMenu
            plan={plan.id}
            at={menu}
            onClose={() => {
              setMenu(undefined);
            }}
          />
        )}
        {shownCard === undefined ? null : (
          <PlanPopover
            action={shownCard}
            onClose={() => {
              setShownCard(undefined);
            }}
          />
        )}
        {/* The drawing is a picture to a screen reader; the list beside it says the same, from the same draw list. */}
        <div className="relative flex min-h-0 min-w-0 flex-1">
          <div
            ref={host}
            role="application"
            aria-label={t('synoptics.drawing', { name })}
            className="min-h-0 min-w-0 flex-1 overflow-hidden"
            dir="ltr"
          />
          <Widgets
            items={items}
            trends={stale ? new Map() : trends}
            ranges={ranges}
            stage={stage}
            counts={stale ? new Map() : new Map([...aggregates.values()].map((c) => [c.scopeId, c]))}
          />
        </div>
        <ElementList
          items={items}
          looks={looks}
          devices={devices}
          followed={followed}
          onActivate={act}
          onMenu={rowMenu}
        />
      </div>
    </section>
  );
}

function ElementList(props: {
  items: readonly DrawItem[];
  looks: ReadonlyMap<string, LiveLook>;
  devices: ReadonlyMap<string, DeviceStateView>;
  followed: ReadonlySet<string>;
  onActivate: (item: DrawItem, double: boolean) => void;
  onMenu: (device: string, row: Element) => void;
}) {
  const t = useT('app');
  // Decoration without a text of its own says nothing to read. What is hidden on the drawing is not listed either.
  const { dir } = useCulture();
  // Tab goes through the list in the order the plan is read.
  const listed = inReadingOrder(
    props.items.filter(
      (i) =>
        (i.type === 'device' || i.label !== '' || i.value !== undefined) && props.looks.get(i.id)?.visible !== false,
    ),
    dir === 'rtl',
  );
  return (
    <nav aria-label={t('synoptics.elements')} className="w-56 shrink-0 overflow-auto border-s border-wp-border ps-2">
      <ul>
        {listed.map((item) => (
          <ElementRow
            key={item.id}
            item={item}
            look={props.looks.get(item.id)}
            deviceName={props.devices.get(item.device ?? '')?.displayName ?? undefined}
            followed={item.device !== undefined && props.followed.has(item.device)}
            onActivate={props.onActivate}
            onMenu={props.onMenu}
          />
        ))}
      </ul>
    </nav>
  );
}

interface RowProps {
  item: DrawItem;
  look: LiveLook | undefined;
  deviceName: string | undefined;
  followed: boolean;
  onActivate: (item: DrawItem, double: boolean) => void;
  onMenu: (device: string, row: Element) => void;
}

/** Drawn again only when what it says changes: a plan lists thousands, and states change many times a second. */
const ElementRow = memo(
  function ElementRow({ item, look, deviceName, followed, onActivate, onMenu }: RowProps) {
    const t = useT('app');
    const name = item.label || (deviceName ?? '');
    const zone = item.location !== undefined || item.members.length > 0;
    if (item.type !== 'device' || item.device === undefined) {
      return (
        <li className="flex items-center justify-between gap-1">
          <span>
            {item.action === undefined ? (
              name
            ) : (
              <button type="button" className="text-wp-accent hover:underline" onClick={() => onActivate(item, false)}>
                {name}
              </button>
            )}{' '}
            {item.value === undefined ? look?.text : look?.noReading === false ? look.text : t('synoptics.noReading')}
          </span>
          {zone ? <StateBadge state={toBadgeState(look?.state)} /> : null}
        </li>
      );
    }
    return (
      <li className="flex items-center justify-between gap-1">
        {/* The same as a click on the drawing; the menu key and a right click give its menu. */}
        <button
          type="button"
          className="text-start text-wp-accent hover:underline"
          onClick={() => onActivate(item, false)}
          onContextMenu={(event) => {
            event.preventDefault();
            onMenu(item.device ?? '', event.currentTarget);
          }}
        >
          {name || t('synoptics.device')}
        </button>
        {/* A device that is not followed has no state to say: it may be in alarm. */}
        {followed ? (
          <StateBadge state={toBadgeState(look?.state)} />
        ) : (
          <span className="text-wp-text-muted">{t('synoptics.notInView')}</span>
        )}
      </li>
    );
  },
  (was, is) =>
    was.item === is.item &&
    was.followed === is.followed &&
    was.deviceName === is.deviceName &&
    was.look?.state === is.look?.state &&
    was.look?.text === is.look?.text &&
    was.look?.noReading === is.look?.noReading &&
    was.onActivate === is.onActivate &&
    was.onMenu === is.onMenu,
);
