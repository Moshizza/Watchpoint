import '@xyflow/react/dist/style.css';
import {
  Background,
  BaseEdge,
  Controls,
  Handle,
  MarkerType,
  MiniMap,
  Position,
  ReactFlow,
  ReactFlowProvider,
  getSmoothStepPath,
  useReactFlow,
  type AriaLabelConfig,
  type Edge,
  type EdgeProps,
  type Node,
  type NodeChange,
  type NodeProps,
} from '@xyflow/react';
import { useT } from '@watchpoint/i18n';
import { TriangleAlert, Unlink } from 'lucide-react';
import { useId, useMemo, useState, type CSSProperties } from 'react';
import { FieldProblems } from '../forms/ObjectEditor.tsx';
import { fieldClass } from '../registry/fields.tsx';
import { buttonClass, Dialog, primaryButtonClass } from '../shared/Dialog.tsx';
import type { EditableStep } from './automationTypes.ts';
import { allSteps, changeOutcomes, edgesOf, freeId, heldFlows, idsIn, stepsOf, type FlowDocument } from './flow.ts';
import {
  addStep,
  connect,
  forgetPlaces,
  looseSteps,
  nextOf,
  openFlow,
  outletsOf,
  place,
  stepsAfter,
  takeOut,
  type Level,
  type Outlet,
  type Point,
} from './graph.ts';
import { drawn, stepSize, wayId, type Route } from './layout.ts';
import { newStep, StepForm } from './stepForms.tsx';
import type { StepMark } from './trial.ts';
import {
  AddStep,
  problemsAt,
  TestMark,
  useStepSummary,
  useStepType,
  useWayTitle,
  type FlowProps,
} from './stepView.tsx';

type StepNodeData = {
  title: string;
  summary: string;
  /** What the last test did; `null`: there was a test, and it did not come here. */
  mark: StepMark | null | undefined;
  /** What is wrong with it, for the mark. */
  problems: number;
  /** Nothing leads to it, and it is not the only one. */
  loose: boolean;
  holds: number;
  outlets: { id: string; title: string | undefined }[];
};
type DrawnStep = Node<StepNodeData, 'step'>;

/** The one end of a step without outcomes; no outcome can be called so. */
const only = '#';
const handleOf = (outlet: Outlet) => outlet.branch ?? only;
const outletAt = (from: string, handle: string | null | undefined): Outlet => ({
  from,
  branch: handle === only ? undefined : (handle ?? undefined),
});

/** Large enough to be hit with a mouse. */
const handleClass = '!size-3';

function StepBox({ data, selected }: NodeProps<DrawnStep>) {
  const t = useT('app');
  return (
    <div
      dir="auto"
      className={`flex h-full flex-col justify-center gap-0.5 rounded border bg-wp-surface px-3 text-wp-text ${
        selected ? 'border-wp-accent ring-2 ring-wp-accent' : 'border-wp-border'
      } ${data.mark === null ? 'opacity-60' : ''}`}
    >
      <Handle type="target" position={Position.Top} className={handleClass} />
      <span className="flex items-center gap-1 text-sm font-medium">
        <TestMark mark={data.mark ?? undefined} />
        <span className="truncate">{data.title}</span>
        {data.loose ? (
          <Unlink
            role="img"
            aria-label={t('config.automations.drawing.loose')}
            className="ms-auto size-4 shrink-0 text-wp-text-muted"
          />
        ) : null}
        {data.problems === 0 ? null : (
          <TriangleAlert
            role="img"
            aria-label={t('config.automations.drawing.problems', { count: data.problems })}
            className={`size-4 shrink-0 text-wp-state-alarm-fg ${data.loose ? '' : 'ms-auto'}`}
          />
        )}
      </span>
      <span className="truncate text-xs text-wp-text-muted">
        {data.holds > 0 ? t('config.automations.drawing.holds', { count: data.holds }) : data.summary}
      </span>
      {data.outlets.map((outlet, at) => (
        <Handle
          key={outlet.id}
          id={outlet.id}
          type="source"
          position={Position.Bottom}
          title={outlet.title}
          className={handleClass}
          style={{ left: `${String(((at + 1) * 100) / (data.outlets.length + 1))}%` }}
        />
      ))}
    </div>
  );
}
type DrawnWay = Edge<{ outlet: Outlet; route?: Route; taken: boolean }, 'way'>;

/** Straight lines from bend to bend with round corners. */
function lineOf(points: readonly Point[]): string {
  const [first, ...rest] = points;
  const last = rest.at(-1);
  if (first === undefined || last === undefined) {
    return '';
  }
  const near = (from: Point, to: Point) => {
    const length = Math.hypot(to.x - from.x, to.y - from.y);
    const part = length === 0 ? 0 : Math.min(8 / length, 0.5);
    return `${String(from.x + (to.x - from.x) * part)},${String(from.y + (to.y - from.y) * part)}`;
  };
  const corners = rest.slice(0, -1).map((corner, at) => {
    const before = points[at] ?? corner;
    const after = points[at + 2] ?? corner;
    return `L${near(corner, before)} Q${String(corner.x)},${String(corner.y)} ${near(corner, after)}`;
  });
  return `M${String(first.x)},${String(first.y)} ${corners.join(' ')} L${String(last.x)},${String(last.y)}`;
}

function WayLine(props: EdgeProps<DrawnWay>) {
  const { sourceX, sourceY, targetX, targetY, sourcePosition, targetPosition, data, label, markerEnd } = props;
  const route = data?.route;
  const [path, labelX, labelY] =
    route === undefined
      ? getSmoothStepPath({ sourceX, sourceY, targetX, targetY, sourcePosition, targetPosition })
      : [
          lineOf([
            { x: sourceX, y: sourceY },
            { x: sourceX, y: sourceY + 8 },
            ...route.bends,
            { x: targetX, y: targetY - 14 },
            { x: targetX, y: targetY },
          ]),
          route.label.x,
          route.label.y,
        ];
  return (
    <BaseEdge
      id={props.id}
      {...(data?.taken === true ? { style: { strokeWidth: 3, stroke: 'var(--wp-accent)' } } : {})}
      path={path}
      label={label}
      labelX={labelX}
      labelY={labelY}
      {...(markerEnd === undefined ? {} : { markerEnd })}
    />
  );
}
const nodeTypes = { step: StepBox };
const edgeTypes = { way: WayLine };

/** The colours of the theme, for what the library draws itself. */
const colours = {
  '--xy-background-color': 'var(--wp-bg)',
  '--xy-background-pattern-color': 'var(--wp-border)',
  '--xy-edge-stroke': 'var(--wp-text-muted)',
  '--xy-edge-stroke-selected': 'var(--wp-accent)',
  '--xy-edge-label-background-color': 'var(--wp-surface)',
  '--xy-edge-label-color': 'var(--wp-text)',
  '--xy-handle-background-color': 'var(--wp-accent)',
  '--xy-handle-border-color': 'var(--wp-bg)',
  '--xy-connectionline-stroke': 'var(--wp-accent)',
  '--xy-minimap-background-color': 'var(--wp-surface)',
  '--xy-minimap-node-background-color': 'var(--wp-text-muted)',
  '--xy-controls-button-background-color': 'var(--wp-surface-raised)',
  '--xy-controls-button-background-color-hover': 'var(--wp-surface)',
  '--xy-controls-button-color': 'var(--wp-text)',
  '--xy-controls-button-color-hover': 'var(--wp-text)',
  '--xy-controls-button-border-color': 'var(--wp-border)',
} as CSSProperties;

type DrawingProps = FlowProps & { undo: (() => void) | undefined; redo: (() => void) | undefined };
type Selected = { step: string } | { way: Outlet } | undefined;

function Drawing(props: DrawingProps) {
  const t = useT('app');
  const typeText = useStepType();
  const summary = useStepSummary();
  const wayTitle = useWayTitle();
  const flowApi = useReactFlow();
  const { parts, document, env, marks, undo, redo } = props;
  const [levels, setLevels] = useState<readonly Level[]>([]);
  const [selected, setSelected] = useState<Selected>(undefined);
  /** Where steps are while they are dragged: the document hears of it when they are let go. */
  const [dragged, setDragged] = useState<ReadonlyMap<string, Point>>(new Map());
  const [refused, setRefused] = useState(false);
  const [removing, setRemoving] = useState<string | undefined>(undefined);

  const open = openFlow(props.flow, props.pointer, levels);
  const { flow, pointer } = open;
  const steps = stepsOf(flow);
  // Laid out again only when the automation changes, not while a step is dragged.
  const { places, routes } = useMemo(
    () => drawn(openFlow(props.flow, props.pointer, levels).flow),
    [props.flow, props.pointer, levels],
  );
  const nameOf = (id: string) => {
    const step = allSteps(props.flow).find((candidate) => candidate.id === id);
    return step === undefined ? id : `${typeText(step.type)} (${id})`;
  };
  const nodeList = Array.isArray(flow['nodes']) ? (flow['nodes'] as unknown[]) : [];
  const pointerOf = (step: (typeof steps)[number]) => `${pointer}/nodes/${String(nodeList.indexOf(step))}`;

  const apply = (next: FlowDocument | undefined) => {
    setRefused(next === undefined);
    if (next !== undefined && next !== flow) {
      props.onChange(open.put(next));
    }
  };
  const select = (next: Selected) => {
    setSelected(next);
    setRefused(false);
  };

  const step =
    selected !== undefined && 'step' in selected
      ? steps.find((candidate) => candidate.id === selected.step)
      : undefined;
  const way =
    selected !== undefined && 'way' in selected && nextOf(flow, selected.way) !== undefined ? selected.way : undefined;

  /** The ends of a step stand in the order of where they lead, so that its ways do not cross at once. */
  const inOrder = (outlets: readonly Outlet[]) => {
    const across = (outlet: Outlet) =>
      routes.get(wayId(outlet))?.label.x ??
      (places.get(nextOf(flow, outlet) ?? '')?.x ?? Infinity) + stepSize.width / 2;
    return outlets.toSorted((a, b) => (across(a) === across(b) ? 0 : across(a) - across(b)));
  };

  const loose = looseSteps(flow);
  const nodes = steps.map((one): DrawnStep => ({
    id: one.id,
    type: 'step',
    position: dragged.get(one.id) ?? places.get(one.id) ?? { x: 0, y: 0 },
    ...stepSize,
    selected: one === step,
    ariaLabel: nameOf(one.id),
    data: {
      title: typeText(one.type),
      summary: summary(one),
      mark: marks === undefined ? undefined : (marks.get(one.id) ?? null),
      loose: loose.includes(one.id),
      problems: problemsAt(parts, one, pointerOf(one), false).length,
      holds: idsIn(one).length,
      outlets: inOrder(outletsOf(flow, one)).map((outlet) => ({
        id: handleOf(outlet),
        title: outlet.branch === undefined ? undefined : wayTitle(one, outlet.branch),
      })),
    },
  }));
  const edges = (edgesOf(flow) ?? []).map((edge): DrawnWay => {
    const outlet: Outlet = { from: edge.from, branch: edge.branch ?? undefined };
    const from = steps.find((one) => one.id === edge.from);
    // While a step is dragged, its ways follow it.
    const route = dragged.has(edge.from) || dragged.has(edge.to) ? undefined : routes.get(wayId(outlet));
    const title = from === undefined || outlet.branch === undefined ? undefined : wayTitle(from, outlet.branch);
    return {
      id: wayId(outlet),
      source: edge.from,
      sourceHandle: handleOf(outlet),
      target: edge.to,
      type: 'way',
      selected: way !== undefined && wayId(way) === wayId(outlet),
      markerEnd: { type: MarkerType.ArrowClosed },
      ariaLabel: t('config.automations.drawing.way', {
        from: nameOf(edge.from),
        to: nameOf(edge.to),
        way: title ?? '',
      }),
      ...(title === undefined ? {} : { label: title }),
      data: {
        outlet,
        // The last test went this way.
        taken: (marks?.get(edge.from)?.ways.has(outlet.branch) ?? false) && marks?.has(edge.to) === true,
        ...(route === undefined ? {} : { route }),
      },
    };
  });

  const onNodesChange = (changes: Iterable<NodeChange<DrawnStep>>) => {
    const moved = new Map(dragged);
    let isDragging = false;
    for (const change of changes) {
      // Enter or space on a step; a click says the same.
      if (change.type === 'select' && change.selected) {
        select({ step: change.id });
      }
      if (change.type === 'position' && change.position !== undefined) {
        moved.set(change.id, change.position);
        isDragging ||= change.dragging === true;
      }
    }
    if (moved.size === 0) {
      return;
    }
    if (isDragging) {
      setDragged(moved);
      return;
    }
    // A click is no move: a step that is laid out stays so until it really goes somewhere.
    const put = new Map(
      [...moved].filter(([id, point]) => {
        const before = places.get(id);
        return before === undefined || Math.abs(before.x - point.x) >= 1 || Math.abs(before.y - point.y) >= 1;
      }),
    );
    setDragged(new Map());
    apply(place(flow, put));
  };

  const add = (type: EditableStep) => {
    const id = freeId(document, type);
    // Into the way that is chosen, or behind the step that is chosen; else it stands for itself until it is connected.
    const into =
      way ??
      (step === undefined
        ? undefined
        : (outletsOf(flow, step).find((outlet) => nextOf(flow, outlet) === undefined) ?? outletsOf(flow, step)[0]));
    apply(addStep(flow, newStep(type, id, document), into));
    setSelected({ step: id });
  };
  const remove = (id: string) => {
    const found = steps.find((candidate) => candidate.id === id);
    if (idsIn(found).length > 0 && removing !== id) {
      setRemoving(id);
      return;
    }
    setRemoving(undefined);
    apply(takeOut(flow, id));
    setSelected(undefined);
  };
  const goTo = (next: readonly Level[]) => {
    setLevels(next);
    select(undefined);
    setDragged(new Map());
  };

  const ariaLabels: Partial<AriaLabelConfig> = {
    'node.a11yDescription.default': t('config.automations.drawing.keys.step'),
    'node.a11yDescription.keyboardDisabled': t('config.automations.drawing.keys.stepOnly'),
    'node.a11yDescription.ariaLiveMessage': () => t('config.automations.drawing.keys.moved'),
    'edge.a11yDescription.default': t('config.automations.drawing.keys.way'),
    'controls.ariaLabel': t('config.automations.drawing.controls.title'),
    'controls.zoomIn.ariaLabel': t('config.automations.drawing.controls.zoomIn'),
    'controls.zoomOut.ariaLabel': t('config.automations.drawing.controls.zoomOut'),
    'controls.fitView.ariaLabel': t('config.automations.drawing.controls.fit'),
    'minimap.ariaLabel': t('config.automations.drawing.controls.map'),
    'handle.ariaLabel': t('config.automations.drawing.controls.handle'),
  };
  /** Where a new step goes. */
  const target =
    way !== undefined
      ? t('config.automations.drawing.intoWay')
      : step !== undefined
        ? t('config.automations.drawing.after', { step: nameOf(step.id) })
        : t('config.automations.drawing.alone');
  /** Steps to look at, each leading to its place in the drawing. */
  const lists = [
    {
      title: t('config.automations.drawing.faulty'),
      listed: nodes.filter((node) => node.data.problems > 0),
      colour: 'text-wp-state-alarm-fg',
    },
    {
      title: t('config.automations.drawing.looseSteps'),
      listed: nodes.filter((node) => node.data.loose),
      colour: 'text-wp-text',
    },
  ];
  const held = steps.find((candidate) => candidate.id === removing);

  return (
    <div className="flex flex-col gap-3" data-testid="drawing">
      {open.levels.length === 0 ? null : (
        <nav aria-label={t('config.automations.drawing.inside')} className="flex flex-wrap items-center gap-2 text-sm">
          <button
            type="button"
            className="underline"
            onClick={() => {
              goTo([]);
            }}
          >
            {t('config.automations.drawing.outermost')}
          </button>
          {open.levels.map((level, at) => (
            <span key={level.step} className="flex items-center gap-2">
              <span aria-hidden="true">/</span>
              <button
                type="button"
                className="underline"
                aria-current={at === open.levels.length - 1 ? 'location' : undefined}
                onClick={() => {
                  goTo(open.levels.slice(0, at + 1));
                }}
              >
                {nameOf(level.step)}
              </button>
            </span>
          ))}
        </nav>
      )}
      <div className="flex flex-wrap items-center gap-2">
        <AddStep place={target} onAdd={add} />
        {/* The two before say it by their names. */}
        <span aria-hidden="true" className="text-sm text-wp-text-muted">
          {target}
        </span>
        <button
          type="button"
          className={buttonClass}
          disabled={!steps.some((one) => 'position' in one)}
          onClick={() => {
            apply(forgetPlaces(flow));
          }}
        >
          {t('config.automations.drawing.arrange')}
        </button>
      </div>
      <div className="h-[32rem] rounded border border-wp-border" dir="ltr" data-testid="drawing-canvas">
        <ReactFlow
          key={open.levels.map((level) => `${level.step}/${level.path}`).join('/')}
          nodes={nodes}
          edges={edges}
          nodeTypes={nodeTypes}
          edgeTypes={edgeTypes}
          style={colours}
          fitView
          fitViewOptions={{ maxZoom: 1 }}
          minZoom={0.1}
          nodesDraggable={!parts.readOnly}
          nodesConnectable={!parts.readOnly}
          // The library's own keys would change nothing here: the document is what counts.
          deleteKeyCode={null}
          selectionKeyCode={null}
          multiSelectionKeyCode={null}
          // The page scrolls over the drawing; the drawing itself is moved by dragging and zoomed with Ctrl.
          preventScrolling={false}
          zoomOnScroll={false}
          ariaLabelConfig={ariaLabels}
          onKeyDown={(event) => {
            if (parts.readOnly) {
              return;
            }
            const command = event.ctrlKey || event.metaKey;
            const key = event.key.toLowerCase();
            const does =
              command && key === 'z' && !event.shiftKey
                ? undo
                : command && (key === 'y' || (key === 'z' && event.shiftKey))
                  ? redo
                  : !command && (key === 'delete' || key === 'backspace')
                    ? step !== undefined
                      ? () => {
                          remove(step.id);
                        }
                      : way !== undefined
                        ? () => {
                            apply(connect(flow, way, undefined));
                            setSelected(undefined);
                          }
                        : undefined
                    : undefined;
            if (does !== undefined) {
              event.preventDefault();
              does();
            }
          }}
          onNodesChange={onNodesChange}
          onEdgesChange={(changes) => {
            for (const change of changes) {
              const outlet = edges.find((edge) => change.type === 'select' && change.selected && edge.id === change.id)
                ?.data?.outlet;
              if (outlet !== undefined) {
                select({ way: outlet });
              }
            }
          }}
          onNodeClick={(_, node) => {
            select({ step: node.id });
          }}
          onEdgeClick={(_, edge) => {
            select(edge.data === undefined ? undefined : { way: edge.data.outlet });
          }}
          onPaneClick={() => {
            select(undefined);
          }}
          isValidConnection={(connection) =>
            connect(flow, outletAt(connection.source, connection.sourceHandle), connection.target) !== undefined
          }
          onConnect={(connection) => {
            apply(connect(flow, outletAt(connection.source, connection.sourceHandle), connection.target));
          }}
        >
          <Background />
          <Controls showInteractive={false} />
          {/* It would cover steps where few are drawn large. */}
          {steps.length > 15 ? <MiniMap pannable zoomable /> : null}
        </ReactFlow>
      </div>
      {refused ? (
        <p role="alert" className="text-sm text-wp-state-alarm">
          {t('config.automations.drawing.refused')}
        </p>
      ) : null}
      {lists.map(({ title, listed, colour }) =>
        listed.length === 0 ? null : (
          <section key={title} aria-label={title} className="flex flex-wrap items-center gap-2 text-sm">
            <h4 className="font-medium">{title}</h4>
            {listed.map((node) => (
              <button
                key={node.id}
                type="button"
                className={`${colour} underline`}
                onClick={() => {
                  select({ step: node.id });
                  void flowApi.setCenter(node.position.x + stepSize.width / 2, node.position.y + stepSize.height / 2, {
                    zoom: 1,
                  });
                }}
              >
                {nameOf(node.id)}
              </button>
            ))}
          </section>
        ),
      )}
      {way === undefined ? null : (
        <button
          type="button"
          className={`${buttonClass} self-start`}
          onClick={() => {
            apply(connect(flow, way, undefined));
            setSelected(undefined);
          }}
        >
          {t('config.automations.drawing.removeWay')}
        </button>
      )}
      {step === undefined ? (
        <p className="text-sm text-wp-text-muted">{t('config.automations.drawing.hint')}</p>
      ) : (
        <section
          aria-label={nameOf(step.id)}
          className="flex flex-col gap-3 rounded border border-wp-border p-3"
          data-testid="drawing-step"
        >
          <header className="flex flex-wrap items-center gap-2">
            <h4 className="text-sm font-medium">{nameOf(step.id)}</h4>
            <button
              type="button"
              className={`${buttonClass} ms-auto`}
              aria-label={t('config.automations.steps.remove', { step: nameOf(step.id) })}
              onClick={() => {
                remove(step.id);
              }}
            >
              {t('config.automations.drawing.remove')}
            </button>
          </header>
          <FieldProblems messages={problemsAt(parts, step, pointerOf(step), true)} />
          <StepForm
            key={step.id}
            step={step}
            pointer={pointerOf(step)}
            parts={parts}
            document={document}
            env={env}
            filled={
              new Set(
                outletsOf(flow, step).flatMap((outlet) =>
                  nextOf(flow, outlet) === undefined || outlet.branch === undefined ? [] : [outlet.branch],
                ),
              )
            }
            onChange={(next) => {
              apply(changeOutcomes(flow, step.id, next));
            }}
          />
          {heldFlows(step).map((one) => (
            <button
              key={one.path}
              type="button"
              className={`${buttonClass} self-start`}
              onClick={() => {
                goTo([...open.levels, { step: step.id, path: one.path }]);
              }}
            >
              {(one.name ?? '') === ''
                ? t('config.automations.drawing.open')
                : t('config.automations.drawing.openNamed', { name: one.name })}
            </button>
          ))}
          <Ways
            flow={flow}
            outlets={outletsOf(flow, step).map((outlet) => ({
              outlet,
              title: outlet.branch === undefined ? undefined : wayTitle(step, outlet.branch),
            }))}
            nameOf={nameOf}
            onChange={(outlet, to) => {
              apply(connect(flow, outlet, to));
            }}
          />
        </section>
      )}
      {removing === undefined || held === undefined ? null : (
        <Dialog
          title={t('config.automations.steps.removeTitle', { step: nameOf(removing) })}
          onClose={() => {
            setRemoving(undefined);
          }}
          footer={
            <button
              type="button"
              className={primaryButtonClass}
              onClick={() => {
                remove(removing);
              }}
            >
              {t('config.automations.steps.removeAll')}
            </button>
          }
        >
          <p className="text-sm">{t('config.automations.steps.removeText', { count: idsIn(held).length })}</p>
          <ul className="list-disc ps-5 text-sm">
            {idsIn(held).map((id) => (
              <li key={id}>{nameOf(id)}</li>
            ))}
          </ul>
        </Dialog>
      )}
    </div>
  );
}

/** Where a step goes on, to choose without a mouse. Steps from which the run would come back are not offered. */
function Ways(props: {
  flow: FlowDocument;
  outlets: readonly { outlet: Outlet; title: string | undefined }[];
  nameOf(id: string): string;
  onChange(outlet: Outlet, to: string | undefined): void;
}) {
  const t = useT('app');
  const id = useId();
  const { flow, outlets, nameOf, onChange } = props;
  return (
    <div className="flex flex-wrap gap-4 text-sm">
      {outlets.map(({ outlet, title }, at) => {
        const now = nextOf(flow, outlet);
        const possible = stepsOf(flow).filter((step) => step.id === now || !stepsAfter(flow, step.id).has(outlet.from));
        return (
          <div key={handleOf(outlet)} className="flex flex-col gap-1">
            <label htmlFor={`${id}-${String(at)}`}>
              {title === undefined
                ? t('config.automations.steps.then')
                : t('config.automations.steps.exit', { way: title })}
            </label>
            <select
              id={`${id}-${String(at)}`}
              className={fieldClass}
              value={now ?? ''}
              onChange={(event) => {
                onChange(outlet, event.target.value === '' ? undefined : event.target.value);
              }}
            >
              <option value="">{t('config.automations.steps.exits.stop')}</option>
              {possible.map((step) => (
                <option key={step.id} value={step.id}>
                  {nameOf(step.id)}
                </option>
              ))}
            </select>
          </div>
        );
      })}
    </div>
  );
}

/** The steps of an automation as a drawing (AUT §9). Loaded only when somebody opens it. */
export default function StepsDrawing(props: DrawingProps) {
  return (
    <ReactFlowProvider>
      <Drawing {...props} />
    </ReactFlowProvider>
  );
}
