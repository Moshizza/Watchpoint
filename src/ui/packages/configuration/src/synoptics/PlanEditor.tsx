import { useCulture, useT } from '@watchpoint/i18n';
import { drawList, pick, readPlan, str } from '@watchpoint/operation/synoptics';
import { useCallback, useEffect, useMemo, useRef, useState, type ReactNode } from 'react';
import { useDrafts } from '../drafts/DraftProvider.tsx';
import type { Problem } from '../shared/configApi.ts';
import { PageError } from '../shared/ConfigPage.tsx';
import { buttonClass } from '../shared/Dialog.tsx';
import { useCodeText } from '../shared/problems.ts';
import { AidFields } from './AidFields.tsx';
import { ArrangeBar } from './ArrangeBar.tsx';
import { BackgroundDialog } from './BackgroundDialog.tsx';
import { freeLayer } from './clipboard.ts';
import { moveBy, remove, setPlan, setScale } from './commands.ts';
import { changeable, rootIds, type PlanDocument, type PlanElement } from './document.ts';
import { CornerFields } from './CornerFields.tsx';
import { DevicesPanel } from './DevicesPanel.tsx';
import { DrawBar } from './DrawBar.tsx';
import { add, elementOf, wayOf, type NewElement, type Tool } from './drawing.ts';
import { ElementList } from './ElementList.tsx';
import { EditorCanvas } from './EditorCanvas.tsx';
import type { EditorStage } from './editorStage.ts';
import { GeometryFields } from './GeometryFields.tsx';
import type { Command, PlanModel } from './history.ts';
import { commandOf, keyOf } from './keys.ts';
import { LayerSelect } from './LayerSelect.tsx';
import { LayersPanel } from './LayersPanel.tsx';
import { rootsOf, type At } from './picking.ts';
import { around, arranged, putDevices, symbolSize } from './placing.ts';
import { LimitFields } from './LimitFields.tsx';
import { asksFor, NewDialog } from './NewDialog.tsx';
import { PlanDialog } from './PlanDialog.tsx';
import { replaceElement } from './properties.ts';
import { PropertyFields } from './PropertyFields.tsx';
import { RulesPanel } from './RulesPanel.tsx';
import { MakeSymbolDialog } from './MakeSymbolDialog.tsx';
import { ScaleDialog } from './ScaleDialog.tsx';
import type { Session } from './session.ts';
import { SideTabs } from './SideTabs.tsx';
import { useSmartSymbols, useSymbolOf } from './smartApi.ts';
import { answersOf, SmartFields } from './SmartFields.tsx';
import { putInstance, setAnswers, symbolsOf } from './smartSymbols.ts';
import { SimulationPanel } from './SimulationPanel.tsx';
import { SlotsDialog } from './SlotsDialog.tsx';
import { SymbolsPanel } from './SymbolsPanel.tsx';
import { useSimulation } from './useSimulation.ts';
import { useAids } from './useAids.ts';
import { useArrange } from './useArrange.ts';

const arrows: Readonly<Record<string, readonly [number, number]>> = {
  ArrowLeft: [-1, 0],
  ArrowRight: [1, 0],
  ArrowUp: [0, -1],
  ArrowDown: [0, 1],
};
/** An arrow key moves by one unit of the plan, with Shift by ten; the view by so many pixels. */
const further = 10;
const viewStep = 60;

/** The element a problem is about: its path leads into the document as it was saved. */
export function elementOfProblem(saved: PlanDocument | undefined, path: string | null | undefined): string | undefined {
  const index = /^\/elements\/(\d+)(?:\/|$)/.exec(path ?? '')?.[1];
  return index === undefined ? undefined : saved?.elements[Number(index)]?.id;
}

/** The plan in the editor: its tools, the drawing, and beside it the elements, their place and the problems. */
export function PlanEditor(props: {
  session: Session;
  model: PlanModel;
  readOnly: boolean;
  problems: readonly Problem[];
  /** How far the saving is, and the button to save now. */
  saving: ReactNode;
}) {
  const t = useT('app');
  const { culture } = useCulture();
  const codeText = useCodeText();
  const { focus } = useDrafts();
  const { session, model, problems } = props;
  const { document, selection } = model;
  const [stage, setStage] = useState<EditorStage>();
  const [panning, setPanning] = useState(false);
  const [settings, setSettings] = useState(false);
  const [background, setBackgroundOpen] = useState(false);
  /** The two points whose distance is asked for. */
  const [measured, setMeasured] = useState<readonly [At, At]>();
  const [chosenTool, setChosenTool] = useState<Tool>();
  /** Something is drawn: undo is about it, and there is nothing to do again. */
  const [drawing, setDrawing] = useState(false);
  /** What was drawn and is not complete by its place alone. */
  const [unfinished, setUnfinished] = useState<NewElement>();
  /** What is changed in the dialog it was made in. */
  const [edited, setEdited] = useState<PlanElement>();
  /** The dialog that makes a smart symbol of the selection. */
  const [making, setMaking] = useState(false);
  /** The smart symbol that is put on the plan, and what was dropped for it. */
  const [placing, setPlacing] = useState<{ symbol: string; device?: string; at: At }>();
  const smart = useSmartSymbols(document);
  const { shown } = smart;
  const simulation = useSimulation(shown);
  const simulating = simulation.invented !== undefined;
  // What is looked at is not what is there: nothing is changed in it.
  const readOnly = props.readOnly || simulating;
  const placed = useSymbolOf(document, placing?.symbol);
  const name = pick(document.name, culture);
  const scale = (document.canvas as Readonly<Record<string, unknown>>)['scaleMetersPerUnit'];
  const metersPerUnit = typeof scale === 'number' && scale > 0 ? scale : undefined;

  const act = useCallback(
    (label: string, command: Command, options?: Parameters<Session['act']>[2]) => {
      if (!simulating) {
        session.act(label, command, options);
      }
    },
    [session, simulating],
  );
  const roots = useMemo(() => {
    const byId = new Map(document.elements.map((e) => [e.id, e]));
    return rootIds(document).flatMap((id) => byId.get(id) ?? []);
  }, [document]);
  const reveal = (element: string) => {
    const root = rootsOf(document).get(element);
    if (root !== undefined) {
      session.select([root]);
      stage?.reveal(root);
    }
  };

  // The Problems panel of the draft leads to the element, once for each click there.
  const asked = focus?.ref.id === document.id ? focus : undefined;
  const answered = useRef<number>(undefined);
  useEffect(() => {
    if (asked === undefined || stage === undefined || answered.current === asked.nonce) {
      return;
    }
    answered.current = asked.nonce;
    const found = elementOfProblem(session.saved(), asked.path);
    if (found !== undefined) {
      reveal(found);
    }
  });

  const { settings: aidSettings, aids, change: changeAids, ofPlan } = useAids(document);
  const noTools = readOnly || freeLayer(document) === undefined;
  /** The scale needs no layer to draw on. */
  const usable = (of: Tool) => (of === 'scale' ? !readOnly : !noTools);
  const tool = chosenTool !== undefined && usable(chosenTool) ? chosenTool : undefined;
  useEffect(() => {
    stage?.draw(tool);
  }, [stage, tool]);
  const chooseTool = (next: Tool | undefined) => {
    setChosenTool(next);
    if (next !== undefined) {
      session.select([]);
      // The keys of the tool are those of the drawing.
      stage?.konva.container().focus();
    }
  };
  const putNew = (element: NewElement) => {
    const id = crypto.randomUUID();
    act('draw', add(element, id), { select: [id] });
  };
  /** What a device becomes that is put on the plan: a smart symbol, or the symbol of its type. */
  const [wished, setWished] = useState('');
  const asSymbol = smart.listed.some(({ id }) => id === wished) ? wished : '';
  /** What is dragged from the list of devices. */
  const dragged = useRef<readonly string[]>(undefined);
  const putMany = (devices: readonly string[], from: At, as: 'row' | 'grid', unit: number) => {
    const size = symbolSize(document, unit);
    const at = arranged(devices.length, from, as, size, document.canvas);
    const { command, ids } = putDevices(devices, at, size, () => crypto.randomUUID());
    act('devices', command, { select: ids });
  };
  const onDraw = (used: Tool, points: Parameters<typeof elementOf>[1], unit: number) => {
    setChosenTool(undefined);
    const [from, to] = [points[0], points.at(-1)];
    if (used === 'scale') {
      setMeasured(from === undefined || to === undefined ? undefined : [from, to]);
      return;
    }
    const element = elementOf(used, points, unit);
    if (element !== undefined) {
      (asksFor(element) ? setUnfinished : putNew)(element);
    }
  };
  const arrange = useArrange(session, document, selection, readOnly, shown);
  const removeSelected = () => {
    act('remove', remove(selection));
  };
  /** While something is drawn the last step is its last corner: a step of the plan would drop it. */
  const step = (way: 'undo' | 'redo') => {
    if (simulating) {
      return;
    }
    if (stage?.isDrawing() !== true) {
      session[way]();
    } else if (way === 'undo') {
      stage.back();
    }
  };
  const keys = (event: KeyboardEvent) => {
    const command = commandOf(event);
    const key = keyOf(event);
    const way = arrows[key];
    let done = true;
    if (command === 'undo' || command === 'redo') {
      step(command);
    } else if (command === 'save') {
      void session.save();
    } else if (command === 'all') {
      session.select([...changeable(document, rootIds(document))]);
    } else if (command !== undefined) {
      arrange.run(command);
    } else if (event.ctrlKey || event.metaKey || event.altKey) {
      done = false;
    } else if (key === 'Enter' && tool !== undefined) {
      stage?.finish();
    } else if (key === 'Backspace' && tool !== undefined) {
      stage?.back();
    } else if (way !== undefined && selection.length > 0 && !readOnly) {
      const by = event.shiftKey ? further : 1;
      act('move', moveBy(selection, way[0] * by, way[1] * by), { merge: `${key} ${selection.join()}` });
    } else if (way !== undefined) {
      stage?.panBy(-way[0] * viewStep, -way[1] * viewStep);
    } else if (key === 'Delete' || key === 'Backspace') {
      removeSelected();
    } else if (key === 'Escape') {
      if (stage?.cancel() !== true) {
        // First what is begun, then the tool, then the selection.
        if (tool === undefined) {
          session.select([]);
        } else {
          setChosenTool(undefined);
        }
      }
    } else if (key === '+' || key === '=') {
      stage?.zoomBy(1.25);
    } else if (key === '-') {
      stage?.zoomBy(0.8);
    } else if (key === '0') {
      stage?.fit();
    } else {
      done = false;
    }
    if (done) {
      event.preventDefault();
    }
  };

  const single = selection.length === 1 ? roots.find((e) => e.id === selection[0]) : undefined;
  const item = useMemo(() => {
    const plan = single === undefined ? undefined : readPlan({ ...shown, elements: [single] });
    return plan === undefined
      ? undefined
      : drawList(plan, { culture, words: { deleted: '', unavailable: '', broken: '' } }).find(
          (i) => i.id === single?.id,
        );
  }, [shown, single, culture]);
  const changed = edited?.type === 'smartSymbolInstance' ? smart.definitionOf(str(edited.definition)) : undefined;
  const locked = readOnly || changeable(document, selection).size === 0;

  const control = (label: string, onClick: () => void, disabled = false, pressed?: boolean) => (
    <button
      type="button"
      className={`${buttonClass} ${pressed === true ? 'bg-wp-accent/15' : ''}`}
      disabled={disabled}
      {...(pressed === undefined ? {} : { 'aria-pressed': pressed })}
      onClick={onClick}
    >
      {t(`config.synoptics.${label}`)}
    </button>
  );
  return (
    <div className="flex min-h-0 flex-1 flex-col gap-2" data-testid="plan-editor" data-editable={!props.readOnly}>
      <div role="toolbar" aria-label={t('config.synoptics.tools')} className="flex flex-wrap items-center gap-1">
        {control('undo', () => step('undo'), readOnly || (!drawing && model.past === undefined))}
        {control('redo', () => step('redo'), readOnly || drawing || model.future === undefined)}
        {control('remove', removeSelected, locked)}
        {control(
          'moveView',
          () => {
            stage?.pan(!panning);
            setPanning(!panning);
          },
          false,
          panning,
        )}
        {control('zoomIn', () => stage?.zoomBy(1.25))}
        {control('zoomOut', () => stage?.zoomBy(0.8))}
        {control('fit', () => stage?.fit())}
        {control(
          'settings',
          () => {
            setSettings(true);
          },
          readOnly,
        )}
        {control(
          'background.button',
          () => {
            setBackgroundOpen(true);
          },
          readOnly,
        )}
        {control('simulation.title', simulation.toggle, false, simulating)}
        <div className="flex flex-1 items-center justify-end gap-2 text-sm">{props.saving}</div>
      </div>
      {simulating ? null : (
        <div className="flex flex-wrap items-end gap-3">
          <ArrangeBar arrange={arrange} />
          <AidFields settings={aidSettings} ofPlan={ofPlan} onChange={changeAids} />
        </div>
      )}
      <div className="flex min-h-0 flex-1 gap-3">
        {simulating ? null : <DrawBar tool={tool} usable={usable} onTool={chooseTool} />}
        {/* Every key of the drawing has a button or a field too. */}
        <div
          className={`flex min-h-0 min-w-0 flex-1 flex-col ${simulating ? 'border-8 border-double border-wp-state-warning-fg' : ''}`}
          data-testid="drawing-frame"
          data-simulating={simulating}
        >
          {simulating ? (
            <p role="status" className="bg-wp-state-warning-bg p-1 text-center font-bold text-wp-state-warning-fg">
              {t('config.synoptics.simulation.band')}
            </p>
          ) : null}
          <EditorCanvas
            document={shown}
            selection={selection}
            readOnly={readOnly}
            aids={aids}
            looks={simulation.looks}
            label={t('config.synoptics.drawing', { name })}
            onSelect={session.select}
            onChange={act}
            onDraw={onDraw}
            onDrawing={setDrawing}
            mayDrop={() => dragged.current !== undefined && !noTools}
            onDrop={(event) => {
              if (stage !== undefined && dragged.current !== undefined) {
                const [first] = dragged.current;
                if (asSymbol !== '' && first !== undefined) {
                  setPlacing({ symbol: asSymbol, device: first, at: stage.dropped(event) });
                } else {
                  putMany(dragged.current, stage.dropped(event), 'row', stage.middle().unit);
                }
                // The row that was dragged may be gone from the list by now: then nobody tells that it was let go.
                dragged.current = undefined;
              }
            }}
            onStage={setStage}
            onKey={keys}
          />
        </div>
        <aside className="flex w-72 shrink-0 flex-col gap-3 text-sm" aria-label={t('config.synoptics.side')}>
          {/* Here, not over the drawing, which would move under the pointer when a tool is chosen. */}
          <p role="status">
            {tool === undefined
              ? t('config.synoptics.selected', { count: selection.length })
              : t(`config.synoptics.draw.how.${wayOf(tool)}`)}
          </p>
          {simulating ? (
            <div className="flex min-h-0 flex-1 flex-col gap-3 overflow-auto">
              <ElementList elements={roots} selection={selection} onSelect={session.select} />
              <SimulationPanel simulation={simulation} selection={selection} />
            </div>
          ) : (
            <SideTabs
              elements={
                <>
                  <ElementList elements={roots} selection={selection} onSelect={session.select} />
                  <div role="status">{arrange.lost ? <p>{t('config.synoptics.arrange.lost')}</p> : null}</div>
                  <SmartFields
                    document={document}
                    selection={selection}
                    readOnly={locked}
                    definitionOf={smart.definitionOf}
                    onMake={() => {
                      setMaking(true);
                    }}
                    onChange={(label, command, options) => {
                      act(label, command, options);
                      return session.state().model?.document;
                    }}
                  />
                  <PropertyFields
                    elements={roots.filter((e) => selection.includes(e.id))}
                    readOnly={locked}
                    onChange={act}
                    onEdit={setEdited}
                  />
                  {single === undefined ? null : (
                    <>
                      {single.type === 'gauge' || single.type === 'bar' ? (
                        <LimitFields key={`${single.id} limits`} element={single} readOnly={locked} onChange={act} />
                      ) : null}
                      <RulesPanel key={`${single.id} rules`} element={single} readOnly={locked} onChange={act} />
                      <GeometryFields key={single.id} element={single} item={item} readOnly={locked} onChange={act} />
                      <CornerFields key={`${single.id} corners`} element={single} readOnly={locked} onChange={act} />
                    </>
                  )}
                  {selection.length === 0 ? null : (
                    <LayerSelect document={document} selection={selection} readOnly={locked} onChange={act} />
                  )}
                </>
              }
              devices={
                <DevicesPanel
                  document={document}
                  disabled={noTools}
                  symbols={smart.listed}
                  asSymbol={asSymbol}
                  onAsSymbol={setWished}
                  onPutAsSymbol={(device) => {
                    if (stage !== undefined) {
                      setPlacing({ symbol: asSymbol, device, at: stage.middle().at });
                    }
                  }}
                  symbolSize={() => symbolSize(document, stage?.middle().unit ?? 1)}
                  onPut={(devices, as) => {
                    if (stage !== undefined) {
                      const { at, unit } = stage.middle();
                      putMany(devices, around(devices.length, at, as, symbolSize(document, unit)), as, unit);
                    }
                  }}
                  onChange={(label, command, select) => {
                    act(label, command, { select });
                  }}
                  onReveal={reveal}
                  onDrag={(devices) => {
                    dragged.current = devices;
                  }}
                />
              }
              symbols={
                <SymbolsPanel
                  document={document}
                  listed={smart.listed}
                  changesSite={smart.changesSite}
                  error={smart.error}
                  disabled={noTools}
                  readOnly={readOnly}
                  onPut={(symbol) => {
                    if (stage !== undefined) {
                      setPlacing({ symbol, at: stage.middle().at });
                    }
                  }}
                  onChange={act}
                />
              }
              layers={<LayersPanel document={document} readOnly={readOnly} onChange={act} />}
            />
          )}
          {problems.length === 0 ? null : (
            <section aria-label={t('config.problems.title')} data-testid="plan-problems">
              <h2 className="font-medium">{t('config.problems.title')}</h2>
              <ul className="flex flex-col gap-1">
                {problems.map((problem, index) => {
                  const element = elementOfProblem(session.saved(), problem.path);
                  const text = `${t(`config.problems.severity.${problem.severity}`)}: ${codeText(problem.code, problem.args)}`;
                  return (
                    <li key={index}>
                      {element === undefined ? (
                        text
                      ) : (
                        <button
                          type="button"
                          className="text-start underline"
                          onClick={() => {
                            reveal(element);
                          }}
                        >
                          {text}
                        </button>
                      )}
                    </li>
                  );
                })}
              </ul>
            </section>
          )}
        </aside>
      </div>
      {unfinished === undefined ? null : (
        <NewDialog
          element={unfinished}
          plan={document.id}
          metersPerUnit={metersPerUnit}
          disabled={noTools}
          onAdd={(element) => {
            putNew(element);
            setUnfinished(undefined);
          }}
          onClose={() => {
            setUnfinished(undefined);
          }}
        />
      )}
      {making ? (
        <MakeSymbolDialog
          document={shown}
          selection={selection}
          listed={smart.listed}
          changesSite={smart.changesSite}
          disabled={readOnly}
          onMake={(command, instance) => {
            act('smart', command, { select: [instance] });
            setMaking(false);
          }}
          onClose={() => {
            setMaking(false);
          }}
        />
      ) : null}
      {placing === undefined || placed.symbol === undefined ? null : (
        <SlotsDialog
          symbol={placed.symbol}
          device={placing.device}
          disabled={noTools}
          onConfirm={(answers) => {
            const id = crypto.randomUUID();
            const { symbol } = placed;
            const own = symbolsOf(document).find((one) => one.id === symbol?.id);
            act('smart', putInstance(id, placing.symbol, answers, placing.at, own), { select: [id] });
            setPlacing(undefined);
          }}
          onClose={() => {
            setPlacing(undefined);
          }}
        />
      )}
      {placing === undefined || placed.error === undefined ? null : <PageError error={placed.error} />}
      {changed === undefined || edited === undefined ? null : (
        <SlotsDialog
          symbol={changed}
          initial={answersOf(edited)}
          disabled={readOnly || changeable(document, [edited.id]).size === 0}
          onConfirm={(answers) => {
            act('property', setAnswers(edited.id, answers));
            setEdited(undefined);
          }}
          onClose={() => {
            setEdited(undefined);
          }}
        />
      )}
      {edited === undefined || edited.type === 'smartSymbolInstance' ? null : (
        <NewDialog
          element={edited}
          plan={document.id}
          metersPerUnit={metersPerUnit}
          disabled={readOnly || changeable(document, [edited.id]).size === 0}
          changing
          onAdd={(element) => {
            act('property', replaceElement(edited.id, element));
            setEdited(undefined);
          }}
          onClose={() => {
            setEdited(undefined);
          }}
        />
      )}
      {background ? (
        <BackgroundDialog
          document={document}
          disabled={readOnly}
          onApply={(command) => {
            act('background', command);
            setBackgroundOpen(false);
          }}
          onClose={() => {
            setBackgroundOpen(false);
          }}
        />
      ) : null}
      {measured === undefined ? null : (
        <ScaleDialog
          points={measured}
          metersPerUnit={metersPerUnit}
          disabled={readOnly}
          onApply={(to) => {
            act('scale', setScale(to));
            setMeasured(undefined);
          }}
          onClose={() => {
            setMeasured(undefined);
          }}
        />
      )}
      {settings ? (
        <PlanDialog
          title={t('config.synoptics.settings')}
          confirm={t('config.synoptics.apply')}
          initial={{
            name: document.name,
            location: document.location ?? undefined,
            width: document.canvas.width,
            height: document.canvas.height,
          }}
          sized
          onConfirm={(to) => {
            act('settings', setPlan(to));
            setSettings(false);
          }}
          onClose={() => {
            setSettings(false);
          }}
        />
      ) : null}
    </div>
  );
}
