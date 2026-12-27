# EXP — Expressions (CEL Subset)

| | |
|---|---|
| Spec id | EXP |
| Projects | `src/service/Watchpoint.Expressions` (C#), `src/ui/packages/expressions` (TypeScript), `tests/expressions/vectors/` (shared conformance vectors) |
| Milestone | M2 |
| Tasks | T2.06 (§4–§7, C#), T2.07 (§8–§9, TypeScript + vectors) |
| Design docs | [Technology stack §2.6](../../docs/architecture/technology-stack.md#26-why-cel-for-expressions) |

## 1. Purpose and scope

A small, safe expression language used wherever configuration needs a condition or a computed
value without code: alarm rule conditions (ALM), synoptic bindings (SYN), automation conditions
(AUT), filters. Syntax is a **subset of Google's CEL**. Expressions cannot loop, cannot have side
effects, have bounded cost, and are **type-checked against the device model** at edit time so
errors are explained in plain language.

### 1.1 Decision: two implementations, one test corpus

The server evaluates expressions on the hot path (alarm conditions on every relevant record), so
it uses a native **C#** evaluator. Clients (synoptics, editors) use a **TypeScript** evaluator.
Both implement the same grammar, type rules and functions, and must pass the same **conformance
vectors** (JSON files shared by both test suites). This replaces the earlier idea of running a
single TypeScript evaluator inside V8 on the server (no V8 dependency before scripting, M8, and
no interop cost per evaluation).

## 2. Dependencies

C#: K, MOD (environment declarations from types). No third-party parser. TypeScript:
`@watchpoint/model`.

## 3. Layout

```
Watchpoint.Expressions/
├── Contracts/IExpressionCompiler.cs, CompiledExpression.cs, ExpressionEnvironment.cs, Diagnostic.cs, IEvaluationContext.cs
├── Internal/Lexer.cs, Parser.cs (Pratt), Ast.cs, TypeChecker.cs, Evaluator.cs, Functions/*.cs, Suggestions.cs
└── ExpressionsModule.cs
src/ui/packages/expressions/src/  lexer.ts, parser.ts, ast.ts, checker.ts, evaluator.ts, functions.ts, completion.ts
tests/expressions/vectors/         *.json (shared)
```

## 4. Language

### 4.1 Lexical

- Identifiers `[A-Za-z_][A-Za-z0-9_]*`; reserved: `true false null in`.
- Literals: integers (`42`, `-7`), decimals (`21.5`), strings (`"text"` or `'text'`, escapes `\" \' \\ \n \t \uXXXX`), booleans, `null`.
- Comments: none. Whitespace insignificant. Max length 2,000 characters.

### 4.2 Grammar (precedence from low to high)

```
expr        := conditional
conditional := or ( "?" expr ":" expr )?
or          := and ( "||" and )*
and         := relation ( "&&" relation )*
relation    := addition ( ( "==" | "!=" | "<" | "<=" | ">" | ">=" | "in" ) addition )?
addition    := multiplication ( ( "+" | "-" ) multiplication )*
multiplication := unary ( ( "*" | "/" | "%" ) unary )*
unary       := ( "!" | "-" )* member
member      := primary ( "." IDENT | "." IDENT "(" args? ")" | "[" expr "]" )*
primary     := literal | IDENT | IDENT "(" args? ")" | "(" expr ")" | "[" args? "]"
args        := expr ( "," expr )*
```

Relations are non-associative (`a < b < c` is a syntax error with a hint).

### 4.3 Types and values

| Type | Values | From `WpValue` |
|---|---|---|
| `bool` | true/false | Bool |
| `int` | 64-bit | Int |
| `decimal` | 28 digits (C# `decimal`, TS `decimal.js-light` MIT) | Decimal |
| `string` | Unicode | String, Enum (enum codes are strings) |
| `timestamp` | UTC instant | Timestamp |
| `duration` | span | Duration |
| `list<T>` | ≤ 1,000 items | List |
| `null` | absence | Null or unknown value |
| `object` (environment objects only: `device`, `event`) | member access only | — |

Rules: `int` and `decimal` mix in arithmetic and comparison (int promoted); no implicit
string↔number conversion; `==`/`!=` between different types is a **type error at check time**
(except with `null`); comparisons with `null` other than `==`/`!=` evaluate to `false`
(runtime) and produce a check-time **warning** when the operand can be null; `&&`/`||` short-circuit
and treat runtime errors in the unevaluated branch as irrelevant (CEL semantics: `false &&
error = false`).

### 4.4 Functions

| Function | Signature | Notes |
|---|---|---|
| `size(x)` / `x.size()` | string/list → int | |
| `s.contains(t)`, `s.startsWith(t)`, `s.endsWith(t)` | string → bool | Ordinal, case-sensitive |
| `s.lower()`, `s.upper()` | string → string | Invariant culture |
| `s.matches(re)` | string → bool | Regex compiled once at check time; .NET `RegexOptions.NonBacktracking` / JS `u` flag; patterns limited to a portable subset (no backreferences, no lookaround) — validated at check time |
| `x in list` | T, list<T> → bool | |
| `has(device.capability)` / `has(device.capability.property)` | → bool | For a capability: true if the type of the device has it, also while no value is known or the device has no state yet. For a property: true if a value is known. What none of the device types in question has is `expr.has.unknown`, and anything but a member of `device` is `expr.function.arguments`: it would always be false (T2.08g). The same in rules, flows and plans (T2.08f) |
| `int(x)`, `decimal(x)`, `string(x)` | conversions | `int(21.7) = 21` (truncation); `string(enum)` identity |
| `duration("PT10S")` | string literal → duration | ISO 8601; **literal argument only** (checked) |
| `timestamp("2026-01-01T00:00:00Z")` | literal → timestamp | |
| `now` | timestamp (variable) | Evaluation time (UTC) |
| `ago(d)` | duration → timestamp | `now - d` |
| `t.hour(tz?)`, `t.dayOfWeek(tz?)`, `t.minute(tz?)` | timestamp → int | `tz` IANA string literal; default site time zone |
| `inSchedule("calendarKey")` | → bool | Calendar from SCH (key literal, checked to exist) |
| `abs(x)`, `min(a, b)`, `max(a, b)`, `round(x, digits)` | numbers | |

No user-defined functions, no macros (`all`, `exists`, `map`, `filter` are **not** supported in
v1 — they are the main cost risk; may be added later with bounded list sizes).

### 4.5 Environments

An `ExpressionEnvironment` declares the variables available in a context, with types derived
from the device model:

| Context | Variables |
|---|---|
| Alarm rule on devices (ALM) | `device` (the evaluated device), `event` (for event triggers), `now` |
| Synoptic binding (SYN) | `device` (bound device), `refs` (map of named device references declared in the element: `refs.mainDoor.doorPosition.position`), `now` |
| Automation condition (AUT) | `trigger` (trigger data), `vars` (automation variables, declared types), `steps` (results of earlier steps), `device` (the device of the trigger), `now`. Their members are declared (`ExprType.Members`): another one is `expr.member.unknown` |

`device` object members:

| Member | Type |
|---|---|
| `device.<capabilityId>.<propertyId>` | property type (enum → string; unknown → null) |
| `device.health.connectivity`, `device.health.faults` | string, list<string> |
| `device.overall` | string (overall state) |
| `device.attributes.<key>` | the type the device types declare (below) |
| `device.tags` | list<string> (tag keys) |
| `device.location` | list<string> (location ids root→leaf) — use `"<locationId>" in device.location` |
| `device.type` | string (type id); `device.isA("ac.door")` → bool |
| `device.name` | string (default display name) |
| `device.maintenance`, `device.enabled` | bool |
| `device.quality("<cap>.<prop>")` | string (`good`, `uncertain`, `bad`, `stale`) |
| `device.changedAgo("<cap>.<prop>")` | duration since last change (null if never) |

`tags`, `location`, `type`, `isA`, `name`, `attributes`, `maintenance` and `enabled` come from the registry and the type catalogue, also for a device without a
state yet (T2.08c). `type` and `isA` name type ids without a version. `quality` is `stale` while the server of the device is unavailable, and null for a property the device never reported.
`changedAgo` counts from the time the value was received.

**Attributes (T2.08d)** have the type of the attribute schema (SCM §4.4) of the device types in question: `string` and `entityRef` are string, a string with `enum`
is checked like an enum property, `number` is decimal, `array` a list.

- **Different types**: `integer` and `number` together are decimal, two enums allow the codes of both, an enum and a string are string. Any others are refused:
  `expr.attribute.types_differ`.
- **Missing**: an attribute only some of the types declare is accepted, without `has(...)`, because an attribute need not be set anyway. Where it is not declared or not
  set it is null, as an unknown value (§4.3). One that no type declares is `expr.attribute.unknown`, also
  when a connector reports it; the message names the attributes there are. Without device types nothing is checked.
- **Stored**: an expression that is stored can stop fitting: until T2.08d every attribute was checked as a string, and a later version of a type can give an attribute
  another type or drop it. It is then compiled again with `ExpressionEnvironment.AttributesUnchecked`, which checks neither key nor type of attributes, nor what `has(...)`, `quality(...)` and `changedAgo(...)` name (T2.08g); when that succeeds
  it goes on and gives what it always gave, because the evaluation looks at values, not at checked types (EXP-U-064). Its module reports it (ALM §4.2, AUT §5, SYN §4.2).
  It is refused only when the expression itself changes: a draft, a publish and an import keep it with a warning where it is stored like that, a rollback keeps any. New text
  is always checked with the real types.
- **Default** (T2.08e): the `default` of the schema is not applied. An attribute that is not set is null, also with a default: what the equipment really uses is not known here,
  and nobody sees the default as the value of the device. An expression can give a value itself: `has(device.attributes.x) ? device.attributes.x : …`.
- A value is compared as it is stored: a connector that reports a duration as a string gives a string, which no comparison with a duration holds for.

**What each place offers (T2.08g).** What is the same is held together by the shared device vectors (§9).

| Member | Alarm rules and automations (service) | Plans (browser) |
|---|---|---|
| `<cap>.<prop>` | the last value, whatever its quality | the same while it is current (quality `good` or `uncertain`, device and server reachable); otherwise the condition is **undecided** |
| `has(device.cap)`, `isA`, `type`, `name` | yes, also without a state | yes |
| `has(device.cap.prop)` | a value is known, whatever its quality | the same |
| `quality("<cap>.<prop>")`, `changedAgo("<cap>.<prop>")` | yes; a text that names no property of the types is `expr.member.unknown`; null for a property never reported; `stale` while the server is unavailable; never below 0 | the same; `now` moves every 10 s |
| `overall`, `health.*` | yes; null without a state | yes |
| `attributes`, `tags`, `location`, `maintenance`, `enabled` | yes, also without a state | **not available** |
| `inSchedule(…)` | yes | **not available** |
| `event.*` | rules on an event | **not available** |
| `device` of an element without a device | – | **not available** (`name` is `device`) |

- **Undecided** (plans): nothing is said, so the appearance rule does not apply and the element stays visible. A device without a state yet leaves every condition undecided.
- **Not available**: `ExpressionEnvironment.Unavailable`. A new text with such a member is refused by name (`expr.member.unavailable`). A plan published with one can still be saved, with a warning;
  that condition stays undecided.

`event` members: `event.kind` (string), `event.severity` (string), `event.payload.<field>`
(typed from the event definition), `event.sourceTime` (timestamp).

When an expression is checked for a **set of device types** (e.g. a rule scoped to "all doors"),
`device` has the members common to all those types; using a member missing in some types is an
error unless guarded by `has(...)` (which makes it a warning-free optional access).

**What guards (T2.08e).** `has(device.cap.prop)` guards that property (P) in the part that counts only when P is there:

| Form | Guarded part |
|---|---|
| `has(P) && …` | right of `&&` |
| `!has(P) \|\| …` | right of `\|\|` |
| `has(P) ? … : …` | first branch |
| `!has(P) ? … : …` | second branch |

**`has(device.cap)`** (T2.08f) guards in the same parts every property that **all** types with this capability have (types can hold different versions of it); one that only some of them have
needs its own `has`. An `optional` capability (SCM §5) counts as the type's: a device can still give no value for it.

`!`, `&&` and `||` combine as in logic: `has(P) && x` guards like `has(P)`; `has(P) || x` guards nothing, because it can be true without P. Nothing else guards: not `P > 3 && has(P)` (the part
stands before the guard), not `has(P) == true`, and not a guard of another property. A property that no type has stays `expr.member.unknown`. A guard changes only what is
accepted, never what an expression gives.

## 5. Compiler contract (C#)

```csharp
public interface IExpressionCompiler
{
    CompileResult Compile(string source, ExpressionEnvironment environment, ExpectedType expected /* Bool for conditions, Any for values */);
}

public sealed record CompileResult(CompiledExpression? Expression, IReadOnlyList<Diagnostic> Diagnostics)
{ public bool Success => Expression is not null && Diagnostics.All(d => d.Severity != DiagnosticSeverity.Error); }

public sealed record Diagnostic(DiagnosticSeverity Severity, string Code, IReadOnlyDictionary<string, object?> Args,
    int Start, int Length /* UTF-16 offsets in source */);

public sealed class CompiledExpression
{
    public string Source { get; }
    public ExprType ResultType { get; }
    public IReadOnlyList<PropertyPath> ReferencedProperties { get; }   // for indexing (ALM) and subscriptions (SYN)
    public IReadOnlyList<string> ReferencedRefs { get; }
    public bool UsesNow { get; }                                        // time-dependent → re-evaluated on ticks
    public IReadOnlyList<string> ReferencedCalendars { get; }
    public EvalResult Evaluate(IEvaluationContext context);
    public string ToAstJson();                                           // canonical AST (same as TS)
}

public interface IEvaluationContext
{
    DateTimeOffset Now { get; }
    bool TryGetVariable(string name, out IExprObject value);
    bool InSchedule(string calendarKey, DateTimeOffset at);
    SiteTimeZone SiteTimeZone { get; }
}
public readonly record struct EvalResult(WpValue Value, string? ErrorCode)   // ErrorCode: "expr.eval.division_by_zero", "expr.eval.limit_exceeded"…
{ public bool AsCondition() => ErrorCode is null && Value.Kind == WpValueKind.Bool && Value.AsBool(); }
```

Limits (checked at compile and enforced at evaluation):

| Limit | Value | Diagnostic |
|---|---|---|
| Source length | 2,000 chars | `expr.too_long` |
| AST nodes | 500 | `expr.too_complex` |
| Nesting depth | 32 | `expr.too_deep` |
| Evaluation steps | 10,000 | runtime `expr.eval.limit_exceeded` |
| List literal / list values | 1,000 items | `expr.list.too_large` |
| Regex evaluation | Linear in the input (`NonBacktracking`, portable subset), no wall-clock timeout: with a match timeout the .NET engine gave spurious timeouts and even wrong `false` results on freshly built instances (T0.20e) | `expr.eval.regex_timeout` only if a process-wide default match timeout is configured |

Performance target: a typical condition (5–10 nodes) evaluates in < 1 µs (C#, no allocations
on the hot path except result boxing avoided via `WpValue` struct). The evaluator is a struct and
variable member paths (`device.a.b`) are resolved once at parse time, so an evaluation allocates
nothing. Unit tests check the allocation-free part (EXP-U-040); the < 1 µs latency is a benchmark
target, not a unit-test assertion (TST §4.7: unit tests never measure wall-clock time).

## 6. Diagnostics (plain language)

| Code | Args | English message (en bundle `errors.expr.*`) |
|---|---|---|
| `expr.syntax.unexpected_token` | `found`, `expected` | "Unexpected `{found}`. Expected {expected}." |
| `expr.syntax.unterminated_string` | — | "A text value is not closed: add a closing quote." |
| `expr.syntax.chained_comparison` | — | "Comparisons cannot be chained. Use `a < b && b < c`." |
| `expr.member.unknown` | `name`, `on`, `suggestions` | "`{on}` has no `{name}`. Did you mean {suggestions}?" |
| `expr.member.not_common` | `name`, `types` | "Not every device in this rule has `{name}` (missing on {types}). Wrap it in `has(...)`." |
| `expr.member.unavailable` | `name` | "{name} cannot be used here: it is not known where this expression runs." |
| `expr.has.unknown` | `name`, `known` (as below: the properties of the capability, or the capabilities), `suggestions` | "No device type here has {name}, so this would never be true. What there is: {known}." |
| `expr.attribute.unknown` | `name`, `known` (at most 20, sorted, `–` for none), `suggestions` | "The device types have no attribute {name}. Known attributes: {known}." |
| `expr.attribute.types_differ` | `name`, `types` | "The device types have this attribute with different types ({types}). Limit the rule to types where it is the same." |
| `expr.type.mismatch` | `op`, `left`, `right` | "Cannot compare {left} with {right}. Use a value of the same kind, for example a number." |
| `expr.enum.unknown_value` | `value`, `allowed` | "`{value}` is not a possible value. Possible values: {allowed}." |
| `expr.function.unknown` | `name`, `suggestions` | |
| `expr.function.arguments` | `name`, `expected` | |
| `expr.calendar.unknown` | `key` | "There is no calendar named `{key}`." |
| `expr.result.not_bool` | `actual` | "This condition must be true or false, but it gives {actual}." |
| `expr.null.comparison` (warning) | `name` | "`{name}` may be unknown; the condition will be false while it is unknown." |
| `expr.regex.unsupported` | `feature` | |

Enum comparisons are checked against the property's enum codes
(`device.doorPosition.position == "opened"` → `expr.enum.unknown_value` with the list).
Suggestions use Damerau-Levenshtein distance ≤ 2 on member names and also match translated
labels (user typed "porte" → suggests `doorPosition`).

## 7. Server usage rules

- Compiled expressions are cached by `(source, environment hash)`.
- Modules evaluate with `EvalResult.AsCondition()`; runtime errors count as `false` and are
  counted per rule (`watchpoint.expressions.errors` by `owner`) and logged at most once per
  minute per owner (event id 2550).
- Expressions referencing `now` or calendars are re-evaluated by their owner on `OnTick`.

## 8. TypeScript implementation (T2.07)

Package `@watchpoint/expressions` (`src/ui/packages/expressions`).

- Same grammar, AST (identical JSON, including System.Text.Json escaping), checker, diagnostics
  codes and arguments, and evaluator semantics; the shared vectors (§9) are the proof.
- Numbers: `int` is a `bigint` with .NET `long` wrap-around (`MinValue / -1`, `MinValue % -1` and
  `abs(MinValue)` are eval errors); `decimal` is an own `bigint`-based implementation of
  `System.Decimal` (96-bit mantissa, scale 0–28, same rounding and `ToString`), not
  `decimal.js-light`, whose precision and rounding differ.
- Time: timestamps are epoch ms (ticks kept for durations); `timestamp("…")` accepts ISO 8601
  only (`yyyy-MM-dd[THH:mm[:ss[.fffffff]][Z|±hh:mm]]`, also in C#); `duration("…")` follows
  `XmlConvert.ToTimeSpan` (Y = 365 days, M = 30 days, no weeks); time zones via
  `Intl.DateTimeFormat` (IANA), an unknown zone falls back to the site zone as in C#.
- Regex: the portable subset is translated to a JavaScript `v`-flag `RegExp` with .NET meanings
  (Unicode `\d \w \s \b`, `.` without `\n`, `$` before a final `\n`, a leading `(?i)`).
  Constructs it cannot map (other inline options, `\p{IsBlock}`, class subtraction) get
  `expr.regex.unsupported` in TypeScript only. JavaScript has no regex timeout:
  `expr.eval.regex_timeout` is server-only.
- Editor services (for Monaco, used by UIF and SYN):

```ts
export type TFunction = (key: string, args?: Record<string, unknown>) => string;   // i18next `t`
export function compile(source: string, env: ExpressionEnvironment, expected: "bool" | "any"): CompileResult;
export function complete(source: string, offset: number, env: ExpressionEnvironment, t: TFunction): CompletionItem[];
export function hover(source: string, offset: number, env: ExpressionEnvironment, t: TFunction): HoverInfo | undefined;
export function describe(compiled: CompiledExpression, t: TFunction): string;   // plain-language rendering: "Door position is Open and Lock state is Unlocked"

interface CompletionItem { insertText: string; label: string; kind: CompletionKind; documentation: string; detail: string; replaceStart: number; replaceLength: number }
interface HoverInfo { start: number; length: number; title: string; type: string; description?: string }
```

- Completion offers members and attributes (with translated labels and types), enum values after `==`, `!=`
  and `in [` on enum properties and attributes (`"open"` with label "Open"), functions and methods with
  signatures, calendar keys in `inSchedule(`, variables, custom functions and keywords. Typed
  text matches the identifier or the translated label ("porte" finds `doorPosition` in French).
- Hover works on expressions with type errors as long as they parse.
- Texts: model labels from the `types` bundle (`types:capabilities.<cap>.name`,
  `…properties.<prop>.name`, `…values.<code>`, `types:types.<typeId>.name`); editor texts in
  `app:expressions.*` (`kinds`, `roots`, `deviceMembers`, `eventMembers`, `functions`,
  `keywords`, `describe` with ICU plurals for durations). A missing text falls back to the
  identifier or the source text.

## 9. Conformance vectors (shared)

`tests/expressions/vectors/*.json`, each file an array of cases:

```json
{ "id": "EXPV-0042",
  "env": "door",                                     // named environment fixture (vectors/environments/door.json)
  "source": "device.doorPosition.position == \"forced\" && device.lockable.lockState == \"locked\"",
  "expected": "bool",
  "context": { "device": { "doorPosition.position": {"k":"enum","v":"forced"}, "lockable.lockState": {"k":"enum","v":"locked"} }, "now": "2026-01-15T09:00:00.000Z" },
  "result": { "k": "bool", "v": true } }
```

or with `"diagnostics": [{ "code": "expr.type.mismatch", "start": 0, "length": 26 }]` or
`"evalError": "expr.eval.division_by_zero"`. Outputs compared: `type` and `ast` (canonical JSON)
on success, every diagnostic in order (`code`, `start`, `length`, `severity` for warnings,
`args` except regex-engine messages), and `result` (`WpValue` JSON) or `evalError`. The full
field list is in `tests/expressions/vectors/README.md`. Authors write the inputs only and fill
in the outputs with the C# suite in update mode (`WATCHPOINT_UPDATE_VECTORS=1`), then review
the diff. Target: ≥ 400 vectors covering every grammar rule, operator, type rule, function,
limit and diagnostic (873 at T2.07). Both test suites load all vectors; a vector failing in
one implementation fails CI (`EXP-C-001`).

`tests/expressions/devices/members.json` (T2.08f, T2.08g) says what `device` itself answers: types, devices with their state and expressions with the result. The device objects of alarm rules, automations and plans each run them
(ALM-U-273, AUT-U-182, SYN-U-194). `ownType`: compiled for the type of the device only; `stored`: refused as new text; `newPlan`: refused in a new plan (SYN-U-197); `plan`: what a plan gives when that is
not `result`.

## 10. Tests

| Id | Layer | Test |
|---|---|---|
| EXP-U-001…010 | U | Lexer: literals, escapes, identifiers, reserved words, length limit, unterminated strings, positions |
| EXP-U-011…020 | U | Parser: precedence of every operator level, member/index/call chains, list literals, conditional, chained comparison error, depth and node limits |
| EXP-U-021…030 | U | Checker: environment members from MOD types (door, area, analog), enum value validation, int/decimal mixing, null warnings, not-common members across types with `has` guard, function signatures, calendars, regex subset, result type bool |
| EXP-U-031…040 | U | Evaluator: arithmetic incl. decimal precision, comparisons, `in`, string functions, conversions, time functions with time zones and DST, `ago`, `inSchedule` via fake calendar, short-circuit with errors, step limit, regex timeout, unknown values as null; EXP-U-040 allocation-free hot path: after 1,000 warm-up evaluations of `device.doorPosition.position == "open"`, 10,000 evaluations allocate < 10,000 bytes in total on the evaluating thread (`GC.GetAllocatedBytesForCurrentThread`; any per-evaluation object would be ≥ 240,000 bytes, the margin absorbs runtime JIT noise) and all return true. No wall-clock assertion (§5, TST §4.7) |
| EXP-U-041…050 | U | TypeScript lexer/parser/checker parity tests (same cases as C#) and AST JSON identical |
| EXP-U-051…060 | U | TypeScript evaluator, completion (members, enum values, functions), hover, plain-language `describe` in en/fr/ar |
| EXP-C-001 | C | All conformance vectors pass in both implementations |

(Each range contains individual test cases with their own ids `EXP-U-0nn` in the test code; the
range rows above list what each group must cover.)

## 11. Tasks

| Task | Sections | Tests |
|---|---|---|
| T2.06 | §4–§7 | EXP-U-001…EXP-U-040 |
| T2.07 | §8, §9 | EXP-U-041…EXP-U-060, EXP-C-001 |
