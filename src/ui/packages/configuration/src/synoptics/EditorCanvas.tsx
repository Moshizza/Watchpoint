import { useQuery } from '@tanstack/react-query';
import { isRtl, useCulture, useT } from '@watchpoint/i18n';
import { useAggregates, useDeviceStates } from '@watchpoint/live';
import { useOperation } from '@watchpoint/operation';
import {
  createPalette,
  createPictures,
  drawList,
  looksOf,
  type LiveLook,
  maxDevices,
  readPlan,
  useLiveStale,
  type Background,
  type Pyramid,
} from '@watchpoint/operation/synoptics';
import { useEffect, useMemo, useRef, useState } from 'react';
import type { PlanDocument } from './document.ts';
import type { Aids } from './snapping.ts';
import { createEditorStage, type EditorStage, type EditorStageOptions } from './editorStage.ts';

/** The background of the document, once its tiles are known. */
function useBackground(document: PlanDocument): Background | undefined {
  const { api } = useOperation();
  const from = useMemo(() => readPlan(document)?.background, [document]);
  const [file, kind, opacity, light] = [from?.file, from?.kind, from?.opacity ?? 1, from?.light === true];
  const pyramid = useQuery({
    queryKey: ['synoptic-tiles', file],
    enabled: kind === 'tiles' && file !== undefined,
    gcTime: 0,
    staleTime: Infinity,
    queryFn: async () => (await api.send<Pyramid>('GET', `/api/v1/synoptics/tiles/${file ?? ''}`)).body,
  }).data;
  return useMemo(() => {
    if (file === undefined) {
      return undefined;
    }
    if (kind === 'tiles') {
      return pyramid === undefined ? undefined : { kind, file, pyramid, opacity, light };
    }
    return { kind: 'picture', file, vector: kind === 'svg', opacity, light };
  }, [file, kind, opacity, light, pyramid]);
}

const none: readonly string[] = [];

/** The states of what is on the plan, as an operator sees them, but nothing hidden and nothing blinking. */
function useLooks(document: PlanDocument, words: EditorStageOptions['words']) {
  const t = useT('app');
  const { culture } = useCulture();
  const stale = useLiveStale();
  const items = useMemo(() => {
    const plan = readPlan(document);
    return plan === undefined ? [] : drawList(plan, words);
  }, [document, words]);
  const key = [...new Set(items.flatMap((i) => [...(i.device === undefined ? [] : [i.device]), ...i.members]))].join();
  const zones = [...new Set(items.flatMap((i) => i.location ?? []))].join();
  // The same list for the same devices: moving an element asks for nothing.
  const devices = useMemo(() => {
    const ids = key === '' ? none : key.split(',');
    return ids.length > maxDevices ? none : ids;
  }, [key]);
  const scopes = useMemo(() => (zones === '' ? [] : zones.split(',').map((id) => ({ kind: 'location', id }))), [zones]);
  const states = useDeviceStates(devices);
  const counts = useAggregates(scopes);
  return useMemo(() => {
    const looks = looksOf(items, {
      devices: states,
      counts: new Map([...counts.values()].map((c) => [c.scopeId, c])),
      connected: !stale,
      culture,
      counted: (state, count) => t(state === 'alarm' ? 'synoptics.alarms' : 'synoptics.faults', { count }),
    });
    return new Map([...looks].map(([id, look]) => [id, { ...look, visible: true, blink: false }]));
  }, [items, states, counts, stale, culture, t]);
}

/** The drawing of the plan in the editor. What it says about the selection and changes goes to the page. */
export function EditorCanvas(props: {
  document: PlanDocument;
  selection: readonly string[];
  readOnly: boolean;
  aids: Aids;
  /** Invented ones in place of the live ones (spec SYN §11): as an operator would see them, blinking and hidden too. */
  looks?: ReadonlyMap<string, LiveLook> | undefined;
  label: string;
  onSelect: EditorStageOptions['onSelect'];
  onChange: EditorStageOptions['onChange'];
  onDraw: EditorStageOptions['onDraw'];
  onDrawing(drawing: boolean): void;
  onStage(stage: EditorStage | undefined): void;
  /** Whether something of this page is dragged that can be put here. */
  mayDrop(): boolean;
  onDrop(event: DragEvent): void;
  /** The keys while the drawing has the focus. */
  onKey(event: KeyboardEvent): void;
}) {
  const t = useT('app');
  const { api } = useOperation();
  const { culture } = useCulture();
  const host = useRef<HTMLDivElement>(null);
  const [stage, setStage] = useState<EditorStage>();
  const { document, selection, readOnly, aids, onStage } = props;
  const told = useRef(props);
  useEffect(() => {
    told.current = props;
  });
  const words = useMemo(
    () => ({
      culture,
      words: {
        deleted: t('synoptics.deleted'),
        unavailable: t('synoptics.unavailable'),
        broken: t('synoptics.broken'),
      },
    }),
    [culture, t],
  );
  const background = useBackground(document);
  const live = useLooks(document, words);
  const looks = props.looks ?? live;

  useEffect(() => {
    const element = host.current;
    if (element === null) {
      return undefined;
    }
    const palette = createPalette(element);
    const pictures = createPictures(api, undefined, palette.variable);
    const created = createEditorStage(element, {
      pictures,
      words,
      rtl: isRtl(words.culture),
      colour: palette.colour,
      stateColour: palette.stateColour,
      onWhite: palette.onWhite,
      onBroken: (id, cause) => {
        console.warn(`synoptics: element ${id} cannot be drawn`, cause);
      },
      onSelect: (ids) => {
        told.current.onSelect(ids);
      },
      onChange: (label, command) => {
        told.current.onChange(label, command);
      },
      onDrawing: (drawing) => {
        told.current.onDrawing(drawing);
      },
      onDraw: (tool, points, unit) => {
        told.current.onDraw(tool, points, unit);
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
    themed.observe(element.ownerDocument.documentElement, {
      attributes: true,
      attributeFilter: ['data-theme', 'style', 'class'],
    });
    setStage(created);
    // The page handles the keys; what is on the plan is in the list beside it.
    element.tabIndex = 0;
    const key = (event: KeyboardEvent) => {
      told.current.onKey(event);
    };
    element.addEventListener('keydown', key);
    const over = (event: DragEvent) => {
      if (told.current.mayDrop()) {
        // Without this nothing can be let go here.
        event.preventDefault();
      }
    };
    const drop = (event: DragEvent) => {
      if (told.current.mayDrop()) {
        event.preventDefault();
        told.current.onDrop(event);
      }
    };
    element.addEventListener('dragover', over);
    element.addEventListener('drop', drop);
    return () => {
      element.removeEventListener('keydown', key);
      element.removeEventListener('dragover', over);
      element.removeEventListener('drop', drop);
      sized.disconnect();
      themed.disconnect();
      created.destroy();
      told.current.onDrawing(false);
      pictures.close();
      setStage(undefined);
    };
  }, [api, words]);

  useEffect(() => {
    onStage(stage);
  }, [stage, onStage]);
  useEffect(() => {
    stage?.show({ document, background, selection, readOnly, aids });
  }, [stage, document, background, selection, readOnly, aids]);
  useEffect(() => {
    stage?.apply(looks);
  }, [stage, looks]);

  return (
    <div
      ref={host}
      // The plan is the same in every language: it is not mirrored.
      dir="ltr"
      role="application"
      aria-label={props.label}
      data-testid="editor-canvas"
      className="min-h-0 min-w-0 flex-1 touch-none overflow-hidden rounded border border-wp-border"
    />
  );
}
