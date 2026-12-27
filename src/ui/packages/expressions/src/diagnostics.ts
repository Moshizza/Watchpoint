/** Error codes (spec EXP §7); the same strings as the C# `ExpressionErrors`. */
export const ExpressionErrors = {
  TooLong: 'expr.too_long',
  TooComplex: 'expr.too_complex',
  TooDeep: 'expr.too_deep',
  ListTooLarge: 'expr.list.too_large',
  UnexpectedToken: 'expr.syntax.unexpected_token',
  UnterminatedString: 'expr.syntax.unterminated_string',
  ChainedComparison: 'expr.syntax.chained_comparison',
  UnknownMember: 'expr.member.unknown',
  MemberNotCommon: 'expr.member.not_common',
  MemberUnavailable: 'expr.member.unavailable',
  HasUnknown: 'expr.has.unknown',
  AttributeUnknown: 'expr.attribute.unknown',
  AttributeTypesDiffer: 'expr.attribute.types_differ',
  TypeMismatch: 'expr.type.mismatch',
  UnknownEnumValue: 'expr.enum.unknown_value',
  UnknownFunction: 'expr.function.unknown',
  FunctionArguments: 'expr.function.arguments',
  UnknownCalendar: 'expr.calendar.unknown',
  ResultNotBool: 'expr.result.not_bool',
  NullComparisonWarning: 'expr.null.comparison',
  UnsupportedRegex: 'expr.regex.unsupported',
  EvalDivisionByZero: 'expr.eval.division_by_zero',
  EvalLimitExceeded: 'expr.eval.limit_exceeded',
  EvalRegexTimeout: 'expr.eval.regex_timeout',
  EvalIndexOutOfRange: 'expr.eval.index_out_of_range',
  EvalError: 'expr.eval.error',
} as const;

export type ExpressionErrorCode = (typeof ExpressionErrors)[keyof typeof ExpressionErrors];

/** Maximum source length in UTF-16 code units (spec EXP §5). */
export const MAX_SOURCE_LENGTH = 2000;

export type DiagnosticArg = string | number | boolean | null | readonly string[];

/** A compile diagnostic: a code from {@link ExpressionErrors}, its arguments and the source span. */
export interface Diagnostic {
  readonly severity: 'error' | 'warning';
  readonly code: string;
  readonly args: Readonly<Record<string, DiagnosticArg>>;
  readonly start: number;
  readonly length: number;
}

export function error(code: string, args: Record<string, DiagnosticArg>, start: number, length: number): Diagnostic {
  return { severity: 'error', code, args, start, length };
}

export function warning(code: string, args: Record<string, DiagnosticArg>, start: number, length: number): Diagnostic {
  return { severity: 'warning', code, args, start, length };
}
