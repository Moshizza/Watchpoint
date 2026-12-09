import { type AstNode, toAstJson } from './ast.ts';
import { check } from './checker.ts';
import type { Diagnostic } from './diagnostics.ts';
import { type EvalResult, type EvaluationContext, evaluate } from './evaluator.ts';
import { tokenize } from './lexer.ts';
import { parse } from './parser.ts';
import type { ExprType, ExpressionEnvironment } from './types.ts';

/** A compiled expression (C# `CompiledExpression`). */
export interface CompiledExpression {
  readonly source: string;
  readonly resultType: ExprType;
  /** `capability.member` paths, in reference order. */
  readonly referencedProperties: readonly string[];
  readonly referencedRefs: readonly string[];
  readonly usesNow: boolean;
  readonly referencedCalendars: readonly string[];
  readonly ast: AstNode;
  /** The type of every node, for hover. */
  readonly nodeTypes: ReadonlyMap<AstNode, ExprType>;
  /** The canonical AST JSON, identical to the C# `ToAstJson()`. */
  toAstJson(): string;
  evaluate(context: EvaluationContext): EvalResult;
}

export interface CompileResult {
  /** Present when no error was found (warnings allowed). */
  readonly expression?: CompiledExpression;
  readonly diagnostics: readonly Diagnostic[];
  readonly success: boolean;
}

const hasError = (diagnostics: readonly Diagnostic[]): boolean => diagnostics.some((d) => d.severity === 'error');

function failed(diagnostics: Diagnostic[]): CompileResult {
  return { diagnostics, success: false };
}

/** Compiles an expression (spec EXP §8): lexer, parser, checker, in the C# order and with its stops. */
export function compile(source: string, env: ExpressionEnvironment, expected: 'bool' | 'any'): CompileResult {
  const lexed = tokenize(source);
  const diagnostics = [...lexed.diagnostics];
  if (hasError(diagnostics)) {
    return failed(diagnostics);
  }
  const parsed = parse(lexed.tokens);
  diagnostics.push(...parsed.diagnostics);
  const ast = parsed.ast;
  if (ast === undefined || hasError(diagnostics)) {
    return failed(diagnostics);
  }
  const checked = check(ast, env, expected);
  diagnostics.push(...checked.diagnostics);
  if (hasError(diagnostics)) {
    return failed(diagnostics);
  }
  let json: string | undefined;
  const expression: CompiledExpression = {
    source,
    resultType: checked.type,
    referencedProperties: checked.referencedProperties,
    referencedRefs: checked.referencedRefs,
    usesNow: checked.usesNow,
    referencedCalendars: checked.referencedCalendars,
    ast,
    nodeTypes: checked.nodeTypes,
    toAstJson: () => (json ??= toAstJson(ast)),
    evaluate: (context) => evaluate(ast, context),
  };
  return { expression, diagnostics, success: true };
}

/** `EvalResult.AsCondition()`: true only for a boolean true without error. */
export function asCondition(result: EvalResult): boolean {
  return result.errorCode === undefined && result.value.k === 'bool' && result.value.v;
}
