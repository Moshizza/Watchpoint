import { useCulture, useT } from '@watchpoint/i18n';
import { drawList, pick, readPlan, type Text } from '@watchpoint/operation/synoptics';
import { useCallback, useEffect, useMemo, useRef, useState, type ReactNode } from 'react';
import { useDrafts } from '../drafts/DraftProvider.tsx';
import type { Problem } from '../shared/configApi.ts';
import { buttonClass } from '../shared/Dialog.tsx';
import { useCodeText } from '../shared/problems.ts';
import { ArrangeBar } from './ArrangeBar.tsx';
import { moveBy, remove, setPlan } from './commands.ts';
import { changeable, rootIds, type PlanDocument, type PlanElement } from './document.ts';
import { EditorCanvas } from './EditorCanvas.tsx';
import type { EditorStage } from './editorStage.ts';
import { AidFields } from './AidFields.tsx';
import { GeometryFields } from './GeometryFields.tsx';
import type { Command, PlanModel } from './history.ts';
import { rootsOf } from './picking.ts';
import { PlanDialog } from './PlanDialog.tsx';
import type { Session } from './session.ts';
import { useAids } from './useAids.ts';
import { arrangeKey, useArrange } from './useArrange.ts';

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
  const { session, model, readOnly, problems } = props;
  const { document, selection } = model;
  const [stage, setStage] = useState<EditorStage>();
  const [panning, setPanning] = useState(false);
  const [settings, setSettings] = useState(false);
  const name = pick(document.name, culture);

  const act = useCallback(
    (label: string, command: Command, options?: Parameters<Session['act']>[2]) => {
      session.act(label, command, options);
    },
    [session],
  );
  const roots = useMemo(() => {
    const byId = new Map(document.elements.map((e) => [e.id, e]));
    return rootIds(document).flatMap((id) => byId.get(id) ?? []);
  }, [document]);
  /** What the list calls an element: its kind, and what is written on it. */
  const titleOf = useCallback(
    (element: PlanElement) => {
      const written = pick((element.label ?? element.text) as Text | undefined, culture);
      const kind = t(`config.synoptics.types.${element.type}`);
      return written === '' ? kind : `${kind} · ${written}`;
    },
    [t, culture],
  );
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

  const { settings: aidSettings, aids, change: changeAids } = useAids();
  const arrange = useArrange(session, document, selection, readOnly);
  const removeSelected = () => {
    act('remove', remove(selection));
  };
  const keys = (event: KeyboardEvent) => {
    const command = event.ctrlKey || event.metaKey;
    const key = event.key.length === 1 ? event.key.toLowerCase() : event.key;
    const way = arrows[key];
    let done = true;
    if (command && key === 'z') {
      (event.shiftKey ? session.redo : session.undo)();
    } else if (command && key === 'y') {
      session.redo();
    } else if (command && key === 's') {
      void session.save();
    } else if (command && key === 'a') {
      session.select([...changeable(document, rootIds(document))]);
    } else if (command && !event.altKey && arrangeKey(key, event.shiftKey) !== undefined) {
      arrange.run(arrangeKey(key, event.shiftKey) ?? 'copy');
    } else if (command || event.altKey) {
      done = false;
    } else if (way !== undefined && selection.length > 0 && !readOnly) {
      const by = event.shiftKey ? further : 1;
      act('move', moveBy(selection, way[0] * by, way[1] * by), { merge: `${key} ${selection.join()}` });
    } else if (way !== undefined) {
      stage?.panBy(-way[0] * viewStep, -way[1] * viewStep);
    } else if (key === 'Delete' || key === 'Backspace') {
      removeSelected();
    } else if (key === 'Escape') {
      if (stage?.cancel() !== true) {
        session.select([]);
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
    const plan = single === undefined ? undefined : readPlan({ ...document, elements: [single] });
    return plan === undefined
      ? undefined
      : drawList(plan, { culture, words: { deleted: '', unavailable: '', broken: '' } }).find(
          (i) => i.id === single?.id,
        );
  }, [document, single, culture]);
  const locked = readOnly || changeable(document, selection).size === 0;

  const tool = (label: string, onClick: () => void, disabled = false, pressed?: boolean) => (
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
    <div className="flex min-h-0 flex-1 flex-col gap-2" data-testid="plan-editor" data-editable={!readOnly}>
      <div role="toolbar" aria-label={t('config.synoptics.tools')} className="flex flex-wrap items-center gap-1">
        {tool('undo', session.undo, readOnly || model.past === undefined)}
        {tool('redo', session.redo, readOnly || model.future === undefined)}
        {tool('remove', removeSelected, locked)}
        {tool(
          'moveView',
          () => {
            stage?.pan(!panning);
            setPanning(!panning);
          },
          false,
          panning,
        )}
        {tool('zoomIn', () => stage?.zoomBy(1.25))}
        {tool('zoomOut', () => stage?.zoomBy(0.8))}
        {tool('fit', () => stage?.fit())}
        {tool(
          'settings',
          () => {
            setSettings(true);
          },
          readOnly,
        )}
        <div className="flex flex-1 items-center justify-end gap-2 text-sm">{props.saving}</div>
      </div>
      <div className="flex flex-wrap items-end gap-3">
        <ArrangeBar arrange={arrange} />
        <AidFields settings={aidSettings} onChange={changeAids} />
      </div>
      <div className="flex min-h-0 flex-1 gap-3">
        {/* Every key of the drawing has a button or a field too. */}
        <div className="flex min-h-0 min-w-0 flex-1">
          <EditorCanvas
            document={document}
            selection={selection}
            readOnly={readOnly}
            aids={aids}
            label={t('config.synoptics.drawing', { name })}
            onSelect={session.select}
            onChange={act}
            onStage={setStage}
            onKey={keys}
          />
        </div>
        <aside
          className="flex w-72 shrink-0 flex-col gap-3 overflow-auto text-sm"
          aria-label={t('config.synoptics.side')}
        >
          <label className="flex flex-col gap-1">
            <span className="font-medium">{t('config.synoptics.elements', { count: roots.length })}</span>
            <select
              multiple
              size={12}
              className="rounded border border-wp-border bg-wp-surface p-1"
              value={selection}
              onChange={(event) => {
                session.select([...event.target.options].flatMap((option) => (option.selected ? [option.value] : [])));
              }}
            >
              {roots.map((element) => (
                <option key={element.id} value={element.id}>
                  {titleOf(element)}
                </option>
              ))}
            </select>
          </label>
          <p role="status">{t('config.synoptics.selected', { count: selection.length })}</p>
          {single === undefined ? null : (
            <GeometryFields key={single.id} element={single} item={item} readOnly={locked} onChange={act} />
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
