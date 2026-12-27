# Expression conformance vectors (spec EXP §9)

Shared by the C# (`tests/service/Watchpoint.Expressions.Tests/ConformanceVectorTests.cs`) and TypeScript
(`src/ui/packages/expressions/src/vectors.test.ts`) implementations; a vector failing in either fails CI
(`EXP-C-001`). Each `*.json` file is an array of cases, one per line:

| Field | Meaning |
|---|---|
| `id` | `EXPV-nnnn`, unique across files |
| `env` | environment fixture in `environments/` (default `empty`) |
| `source`, `expected` | the expression and `"bool"` or `"any"` |
| `context` | optional: `now` (default `2026-01-15T09:00:00.000Z`), `timeZone` (default `UTC`), `calendars` (active keys), `methods` (`{"quality": {"<first string argument>": WpValue}}` on `device`), `functions` (`{"name": WpValue}`); any other key is a variable whose members are given by dotted path (`"device": {"doorPosition.position": {"k":"enum","v":"open"}}`) |
| `diagnostics` | all diagnostics in order: `code`, `start`, `length`, `severity` (warnings only) and `args` (omitted for regex-engine messages, which are not portable) |
| `type`, `ast` | result type and canonical AST JSON when compilation succeeds |
| `result` / `evalError` | the value (`WpValue` JSON) or the error code of evaluating in `context` |

To add vectors, write `id`, `env`, `source`, `expected` and `context`, then run the C# test with
`WATCHPOINT_UPDATE_VECTORS=1` to fill in the outputs, review the diff, and run both suites.

The vectors of `attributes-unchecked` (except EXPV-0938) are expressions from before attributes had their type (T2.08d): their results come from the version before it.
They must never change (`EXP-U-064`): stored rules, automations and plans rely on them.
