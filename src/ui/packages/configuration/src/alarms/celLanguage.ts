import {
  compile,
  complete,
  hover,
  type CompletionKind,
  type Diagnostic,
  type ExpressionEnvironment,
  type TFunction,
} from '@watchpoint/expressions';

/** Monaco's language id of the expression language (EXP, a CEL subset). */
export const celLanguageId = 'wp-cel';

/** A position in a Monaco model (1-based line and column). */
export interface CelPosition {
  lineNumber: number;
  column: number;
}

export interface CelRange {
  startLineNumber: number;
  startColumn: number;
  endLineNumber: number;
  endColumn: number;
}

/** The part of a Monaco text model the language services use. */
export interface CelModel {
  getValue(): string;
  getOffsetAt(position: CelPosition): number;
  getPositionAt(offset: number): CelPosition;
}

/** Why completion is asked for: the character that was typed, or none when it is asked for by hand. */
export interface CelCompletionContext {
  triggerCharacter?: string | undefined;
}

export interface CelMarker extends CelRange {
  severity: number;
  message: string;
  code: string;
}

/**
 * The part of the Monaco API the CEL editor uses (`monaco-editor` matches it); tests give a fake (UIF-U-077/078: jsdom
 * cannot run Monaco itself).
 */
export interface MonacoApi {
  languages: {
    register(language: { id: string }): void;
    setMonarchTokensProvider(id: string, language: unknown): void;
    setLanguageConfiguration(id: string, configuration: unknown): void;
    registerCompletionItemProvider(
      id: string,
      provider: {
        triggerCharacters?: string[];
        provideCompletionItems(
          model: CelModel,
          position: CelPosition,
          context?: CelCompletionContext,
        ): { suggestions: unknown[] };
      },
    ): unknown;
    registerHoverProvider(
      id: string,
      provider: { provideHover(model: CelModel, position: CelPosition): unknown },
    ): unknown;
    CompletionItemKind: Record<string, number>;
  };
  editor: {
    setModelMarkers(model: CelModel, owner: string, markers: CelMarker[]): void;
  };
  MarkerSeverity: { Error: number; Warning: number };
}

/** Monarch tokens of the expression language: keywords, identifiers, strings, numbers, durations, operators, brackets. */
export const celTokens = {
  keywords: ['true', 'false', 'null', 'in'],
  operators: ['==', '!=', '<=', '>=', '<', '>', '&&', '||', '!', '+', '-', '*', '/', '%', '?', ':'],
  symbols: /[=><!~?:&|+\-*/%]+/,
  tokenizer: {
    root: [
      [/[a-zA-Z_][\w]*/, { cases: { '@keywords': 'keyword', '@default': 'identifier' } }],
      { include: '@whitespace' },
      [/[()[\]]/, '@brackets'],
      [/@symbols/, { cases: { '@operators': 'operator', '@default': '' } }],
      [/\d+\.\d+/, 'number.float'],
      [/\d+/, 'number'],
      [/[.,]/, 'delimiter'],
      [/"([^"\\]|\\.)*$/, 'string.invalid'],
      [/"/, { token: 'string.quote', bracket: '@open', next: '@string' }],
    ],
    string: [
      [/[^\\"]+/, 'string'],
      [/\\./, 'string.escape'],
      [/"/, { token: 'string.quote', bracket: '@close', next: '@pop' }],
    ],
    whitespace: [[/[ \t\r\n]+/, 'white']],
  },
} as const;

export const celConfiguration = {
  brackets: [
    ['(', ')'],
    ['[', ']'],
  ],
  autoClosingPairs: [
    { open: '(', close: ')' },
    { open: '[', close: ']' },
    { open: '"', close: '"', notIn: ['string'] },
  ],
} as const;

const completionKinds: Record<CompletionKind, string> = {
  variable: 'Variable',
  member: 'Field',
  property: 'Property',
  enumValue: 'EnumMember',
  function: 'Function',
  method: 'Method',
  calendar: 'Constant',
  keyword: 'Keyword',
};

/** What each editor's model compiles against: the scope's types and the rule's functions (EXP §8). */
interface ModelServices {
  env(): ExpressionEnvironment;
  t: TFunction;
}

const services = new WeakMap<CelModel, ModelServices>();
const registered = new WeakSet<MonacoApi>();

/** The language services of one editor's model: completion and hover use its environment. */
export function attachCelModel(model: CelModel, env: () => ExpressionEnvironment, t: TFunction): void {
  services.set(model, { env, t });
}

function rangeOf(model: CelModel, start: number, length: number): CelRange {
  const from = model.getPositionAt(start);
  const to = model.getPositionAt(start + length);
  return {
    startLineNumber: from.lineNumber,
    startColumn: from.column,
    endLineNumber: to.lineNumber,
    endColumn: to.column,
  };
}

/** Whether the text before the offset ends with a whole string: its last quote closes one. */
const endsString = (source: string, offset: number) =>
  /^(?:[^"]|"(?:[^"\\]|\\.)*")*"(?:[^"\\]|\\.)*"$/s.test(source.slice(0, offset));

/** Completion proposals at a position, as Monaco `CompletionItem`s (UIF-U-077). */
export function celCompletions(
  monaco: MonacoApi,
  model: CelModel,
  position: CelPosition,
  context?: CelCompletionContext,
) {
  const found = services.get(model);
  const source = model.getValue();
  const offset = model.getOffsetAt(position);
  // A quote opens the values of a string. The one that closes it asks for nothing: a list would lie over the problems and take Enter.
  if (found === undefined || (context?.triggerCharacter === '"' && endsString(source, offset))) {
    return { suggestions: [] };
  }
  const items = complete(source, offset, found.env(), found.t);
  return {
    suggestions: items.map((item) => ({
      label: item.label,
      insertText: item.insertText,
      kind: monaco.languages.CompletionItemKind[completionKinds[item.kind]] ?? 0,
      detail: item.detail,
      documentation: item.documentation,
      // Typed text matches the identifier or its translated label (EXP §8).
      filterText: `${item.label} ${item.documentation}`,
      range: rangeOf(model, item.replaceStart, item.replaceLength),
    })),
  };
}

/** Hover text at a position. */
export function celHover(model: CelModel, position: CelPosition) {
  const found = services.get(model);
  if (found === undefined) {
    return null;
  }
  const info = hover(model.getValue(), model.getOffsetAt(position), found.env(), found.t);
  if (info === undefined) {
    return null;
  }
  return {
    range: rangeOf(model, info.start, info.length),
    contents: [
      { value: `**${info.title}** · ${info.type}` },
      ...(info.description === undefined ? [] : [{ value: info.description }]),
    ],
  };
}

/** Registers the language and its providers once per Monaco instance. */
export function registerCelLanguage(monaco: MonacoApi): void {
  if (registered.has(monaco)) {
    return;
  }
  registered.add(monaco);
  monaco.languages.register({ id: celLanguageId });
  monaco.languages.setMonarchTokensProvider(celLanguageId, celTokens);
  monaco.languages.setLanguageConfiguration(celLanguageId, celConfiguration);
  monaco.languages.registerCompletionItemProvider(celLanguageId, {
    triggerCharacters: ['.', '"', '('],
    provideCompletionItems: (model, position, context) => celCompletions(monaco, model, position, context),
  });
  monaco.languages.registerHoverProvider(celLanguageId, {
    provideHover: (model, position) => celHover(model, position),
  });
}

/** The type-check diagnostics of an expression (the TS implementation of EXP, same codes as the server). */
export function celDiagnostics(
  source: string,
  env: ExpressionEnvironment,
  expected: 'bool' | 'any',
): readonly Diagnostic[] {
  return source.trim() === '' ? [] : compile(source, env, expected).diagnostics;
}

/** What an unknown name may be meant to be (EXP §6), each with the expression in which it takes the place of that name. */
export function celFixes(source: string, diagnostic: Diagnostic): { suggestion: string; source: string }[] {
  const { name, suggestions } = diagnostic.args;
  if (typeof name !== 'string' || name === '' || typeof suggestions !== 'string' || suggestions === '') {
    return [];
  }
  const at = source.slice(0, diagnostic.start + diagnostic.length).lastIndexOf(name);
  if (at < diagnostic.start) {
    return [];
  }
  return suggestions.split(', ').map((suggestion) => ({
    suggestion,
    source: source.slice(0, at) + suggestion + source.slice(at + name.length),
  }));
}

/** Diagnostics as Monaco markers on a model (UIF-U-078). */
export function celMarkers(
  monaco: MonacoApi,
  model: CelModel,
  diagnostics: readonly Diagnostic[],
  message: (diagnostic: Diagnostic) => string,
): CelMarker[] {
  return diagnostics.map((diagnostic) => ({
    ...rangeOf(model, diagnostic.start, Math.max(diagnostic.length, 1)),
    severity: diagnostic.severity === 'error' ? monaco.MarkerSeverity.Error : monaco.MarkerSeverity.Warning,
    message: message(diagnostic),
    code: diagnostic.code,
  }));
}
