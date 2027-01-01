import type { ExpressionEnvironment } from '@watchpoint/expressions';
import { useT } from '@watchpoint/i18n';
import { Button, Select } from '@watchpoint/ui';
import { CircleX, TriangleAlert } from 'lucide-react';
import { createContext, useContext, useEffect, useId, useMemo, useRef, useState } from 'react';
import { PageError } from '../shared/ConfigPage.tsx';
import { useCodeText } from '../shared/problems.ts';
import type { ConditionTest } from './alarmApi.ts';
import {
  attachCelModel,
  celDiagnostics,
  celFixes,
  celLanguageId,
  celMarkers,
  registerCelLanguage,
  type CelModel,
  type MonacoApi,
} from './celLanguage.ts';
import { useAlarmApi, useExpressionText } from './queries.ts';

/** One Monaco editor instance (the members the CEL editor uses). */
export interface CelEditorInstance {
  getModel(): CelModel | null;
  getValue(): string;
  setValue(value: string): void;
  onDidChangeModelContent(listener: () => void): { dispose(): void };
  updateOptions(options: { readOnly?: boolean | undefined }): void;
  dispose(): void;
}

/** Monaco with the editor factory. */
export interface MonacoRuntime extends MonacoApi {
  editor: MonacoApi['editor'] & {
    create(container: HTMLElement, options: Record<string, unknown>): CelEditorInstance;
    /** For all editors on the page. */
    setTheme(name: string): void;
  };
}

/** The colours of the editor that go with those of the page (`applyTheme`). */
const themeNow = () => {
  const theme = document.documentElement.dataset['theme'];
  return theme === 'light' ? 'vs' : theme === 'high-contrast' ? 'hc-black' : 'vs-dark';
};

export type MonacoLoader = () => Promise<MonacoRuntime>;

let loading: Promise<MonacoRuntime> | undefined;

/**
 * Loads Monaco once, on first use (it is large): only the editor core and its base worker, no other language. The core shows
 * neither suggestions nor hovers by itself: what is given to it about the language is seen only with these parts.
 */
export const loadMonaco: MonacoLoader = () => {
  loading ??= Promise.all([
    import('monaco-editor/editor/editor.api'),
    import('monaco-editor/editor/editor.worker?worker'),
    // `features/suggest/register` has the inline ones only, not the list.
    // @ts-expect-error -- this part of Monaco has no types; it only registers itself.
    import('monaco-editor/editor/contrib/suggest/browser/suggestController'),
    import('monaco-editor/features/hover/register'),
    import('monaco-editor/features/bracketMatching/register'),
  ]).then(([monaco, worker]) => {
    (globalThis as { MonacoEnvironment?: unknown }).MonacoEnvironment = { getWorker: () => new worker.default() };
    return monaco as unknown as MonacoRuntime;
  });
  return loading;
};

/** Where the CEL editors get Monaco from; tests give a fake (jsdom cannot run Monaco). */
export const MonacoContext = createContext<MonacoLoader>(loadMonaco);

/** The value of a tested expression as text. */
function shownValue(value: ConditionTest['value']): string {
  if (value === null) {
    return '';
  }
  return typeof value.v === 'string' ? value.v : JSON.stringify(value.v ?? null);
}

/**
 * "Test against device" (UIF §9): evaluates the expression with a device's current values on the server
 * (`POST /alarm-rules/test-condition`), the devices offered being the scope preview's sample.
 */
function DeviceTest(props: { expression: string; devices: readonly { id: string; name: string }[] }) {
  const t = useT('app');
  const codeText = useCodeText();
  const alarms = useAlarmApi();
  const [device, setDevice] = useState('');
  const [result, setResult] = useState<ConditionTest | undefined>(undefined);
  const [error, setError] = useState<unknown>(undefined);
  const [running, setRunning] = useState(false);
  const selectId = useId();
  const run = async () => {
    setRunning(true);
    setError(undefined);
    try {
      setResult(await alarms.testCondition(props.expression, device));
    } catch (failure) {
      setResult(undefined);
      setError(failure);
    } finally {
      setRunning(false);
    }
  };
  return (
    <div className="flex flex-col gap-1 rounded border border-wp-border p-2 text-sm" data-testid="cel-test">
      <div className="flex flex-wrap items-center gap-2">
        <label htmlFor={selectId}>{t('config.alarms.cel.testDevice')}</label>
        <Select
          id={selectId}
          size="sm"
          className="w-auto!"
          value={device}
          onChange={(event) => {
            setDevice(event.target.value);
          }}
        >
          <option value="">{t('config.alarms.cel.pickDevice')}</option>
          {props.devices.map((candidate) => (
            <option key={candidate.id} value={candidate.id}>
              {candidate.name}
            </option>
          ))}
        </Select>
        <Button
          size="sm"
          disabled={device === '' || props.expression.trim() === '' || running}
          onClick={() => void run()}
        >
          {t('config.alarms.cel.test')}
        </Button>
      </div>
      {error === undefined ? null : <PageError error={error} />}
      {result === undefined ? null : (
        <div role="status" data-testid="cel-test-result">
          {result.type === null ? null : (
            <span>{t('config.alarms.cel.testValue', { value: shownValue(result.value), type: result.type })}</span>
          )}
          <ul>
            {result.diagnostics.map((diagnostic, index) => (
              <li key={index} className="flex items-start gap-1.5 font-semibold">
                <CircleX className="mt-0.5 size-4 shrink-0" aria-hidden="true" />
                <span>{codeText(diagnostic.code, diagnostic.args)}</span>
              </li>
            ))}
          </ul>
        </div>
      )}
    </div>
  );
}

/**
 * The expression editor (UIF §9): Monaco with the CEL language (tokens, brackets, completion of the scope's
 * variables, properties and functions, hover), live type-check with the TS implementation of EXP shown as markers and
 * as a list under the editor, and an optional "test against device" panel. Code stays left-to-right in RTL locales.
 */
export function CelEditor(props: {
  label: string;
  value: string;
  onChange(value: string): void;
  env: ExpressionEnvironment;
  expected: 'bool' | 'any';
  readOnly?: boolean | undefined;
  /** Devices to test the expression against; no panel without them. */
  testDevices?: readonly { id: string; name: string }[];
  testId?: string;
}) {
  const t = useT('app');
  const codeText = useCodeText();
  const load = useContext(MonacoContext);
  const container = useRef<HTMLDivElement>(null);
  const editor = useRef<CelEditorInstance | undefined>(undefined);
  const monaco = useRef<MonacoRuntime | undefined>(undefined);
  const latest = useRef(props);
  /** The text the editor has, and those it told of that have not come back yet: the form may be drawn later than a person types. */
  const text = useRef(props.value);
  const told = useRef<string[]>([]);
  const [ready, setReady] = useState(false);
  const [failed, setFailed] = useState<unknown>(undefined);
  const labelId = useId();
  useEffect(() => {
    latest.current = props;
  });

  const translate = useExpressionText();
  const diagnostics = useMemo(
    () => celDiagnostics(props.value, props.env, props.expected),
    [props.value, props.env, props.expected],
  );

  useEffect(() => {
    let disposed = false;
    let subscription: { dispose(): void } | undefined;
    load().then(
      (runtime) => {
        if (disposed || container.current === null) {
          return;
        }
        registerCelLanguage(runtime);
        monaco.current = runtime;
        text.current = latest.current.value;
        const instance = runtime.editor.create(container.current, {
          value: latest.current.value,
          language: celLanguageId,
          theme: themeNow(),
          readOnly: latest.current.readOnly === true,
          minimap: { enabled: false },
          lineNumbers: 'off',
          wordWrap: 'on',
          automaticLayout: true,
          scrollBeyondLastLine: false,
          ariaLabel: latest.current.label,
        });
        editor.current = instance;
        const model = instance.getModel();
        if (model !== null) {
          attachCelModel(model, () => latest.current.env, translate);
        }
        subscription = instance.onDidChangeModelContent(() => {
          const value = instance.getValue();
          if (value !== text.current) {
            text.current = value;
            told.current.push(value);
            latest.current.onChange(value);
          }
        });
        setReady(true);
      },
      (error: unknown) => {
        if (!disposed) {
          setFailed(error);
        }
      },
    );
    return () => {
      disposed = true;
      subscription?.dispose();
      editor.current?.dispose();
      editor.current = undefined;
    };
    // The editor is created once; later props reach it through `latest` and the effects below.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [load]);

  useEffect(() => {
    if (!ready) {
      return undefined;
    }
    const follow = () => monaco.current?.editor.setTheme(themeNow());
    // The page may have changed while the editor was loaded.
    follow();
    const observer = new MutationObserver(follow);
    observer.observe(document.documentElement, { attributeFilter: ['data-theme'] });
    return () => {
      observer.disconnect();
    };
  }, [ready]);

  // A value set from outside (the condition builder, a reload) replaces the editor's text; one the editor told of itself does not:
  // it may be behind what was typed since.
  useEffect(() => {
    if (!ready || editor.current === undefined) {
      return;
    }
    if (props.value === text.current) {
      told.current = [];
      return;
    }
    const back = told.current.indexOf(props.value);
    if (back >= 0) {
      told.current.splice(0, back + 1);
      return;
    }
    told.current = [];
    text.current = props.value;
    editor.current.setValue(props.value);
  }, [ready, props.value]);

  useEffect(() => {
    editor.current?.updateOptions({ readOnly: props.readOnly === true });
  }, [ready, props.readOnly]);

  useEffect(() => {
    const model = editor.current?.getModel();
    if (!ready || monaco.current === undefined || model === null || model === undefined) {
      return;
    }
    monaco.current.editor.setModelMarkers(
      model,
      celLanguageId,
      celMarkers(monaco.current, model, diagnostics, (diagnostic) => codeText(diagnostic.code, diagnostic.args)),
    );
  }, [ready, diagnostics, codeText]);

  return (
    <div className="flex flex-col gap-1 text-sm" data-testid={props.testId ?? 'cel-editor'}>
      <span id={labelId} className="font-semibold">
        {props.label}
      </span>
      {failed === undefined ? null : <PageError error={failed} />}
      {ready ? null : <span className="text-wp-text-muted">{t('config.alarms.cel.loading')}</span>}
      <div
        ref={container}
        dir="ltr"
        aria-labelledby={labelId}
        className="min-h-16 rounded border border-wp-border"
        // Escape closes the suggestions of the editor: a dialog around it would close with everything that was written.
        data-own-escape
        data-testid="cel-monaco"
      />
      <ul aria-live="polite" data-testid="cel-problems">
        {diagnostics.map((diagnostic, index) => (
          <li key={index} className="flex items-start gap-1.5 font-semibold">
            {diagnostic.severity === 'error' ? (
              <CircleX className="mt-0.5 size-4 shrink-0" aria-hidden="true" />
            ) : (
              <TriangleAlert className="mt-0.5 size-4 shrink-0" aria-hidden="true" />
            )}
            <span>
              {codeText(diagnostic.code, diagnostic.args)}
              {props.readOnly === true
                ? null
                : celFixes(props.value, diagnostic).map((fix) => (
                    <span key={fix.suggestion}>
                      {' '}
                      {t('config.alarms.cel.didYouMean', { suggestion: fix.suggestion })}{' '}
                      <Button size="sm" onClick={() => props.onChange(fix.source)}>
                        {t('config.alarms.cel.use', { suggestion: fix.suggestion })}
                      </Button>
                    </span>
                  ))}
            </span>
          </li>
        ))}
      </ul>
      {props.testDevices === undefined ? null : <DeviceTest expression={props.value} devices={props.testDevices} />}
    </div>
  );
}
