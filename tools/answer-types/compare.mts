/**
 * Compares the answer types that the two UIs write by hand with the generated types of the API, and fails when one says something
 * else (API §5.7, API-U-112). It runs with `pnpm run typecheck`, so in CI too.
 *
 *   node tools/answer-types/compare.mts [--all] [answers.json]        (Node 24, after `pnpm install` in src/ui)
 *
 * `--all` lists the requests that fit as well. With answers recorded from a node (record.spec.ts beside this file) it compares with
 * those where there is one, and only reports. "NOT SENT" is a name the node does not know.
 *
 * It finds a request by how it is written: `useApiQuery<T>(…)`, `api.send<T>(…)`, `(…api.request(…)) as T`, and every other call with one
 * type and a path of the API. New code needs no type of its own: it takes the generated one.
 */
import { readFileSync } from "node:fs";
import { createRequire } from "node:module";
import { resolve } from "node:path";

const ui = resolve(import.meta.dirname, "../../src/ui");
const ts = createRequire(`${ui}/package.json`)("typescript");
const packages = `${ui}/packages`;
const parts = ["operation", "configuration"];
const schemaFile = `${ui}/packages/api-client/src/generated/schema.d.ts`;
const everything = process.argv.includes("--all");
const file = process.argv.slice(2).find((a) => !a.startsWith("--"));
const recorded: Record<string, any> = file
  ? JSON.parse(readFileSync(file, "utf8"))
  : {};

/** Differences that stay, each for its reason. The list only gets shorter: one that is not needed any more is an error. */
const written =
  "the server always sends it; the document only knows that a request may leave it out";
const mayDiffer: Record<string, string> = {
  "GET /api/v1/alarm-rules[].version": written,
  "GET /api/v1/alarm-rules[].lifecycle.repeat": written,
  "GET /api/v1/alarm-rules/{}.version": written,
  "GET /api/v1/alarm-rules/{}.lifecycle.repeat": written,
  "GET /api/v1/procedures[].id": "only a request to make one has no id",
  "GET /api/v1/procedures/{}.id": "only a request to make one has no id",
  "GET /api/v1/licensing/status.usage.unitsByClass": written,
  "GET /api/v1/licensing/status.usage.unitsByCategory": written,
  "GET /api/v1/types/{} no such operation":
    "PlanPage puts `{id}/versions/{version}` together in a list; cameras.ts reads the same type",
  "POST (a path that is not in the code here) no such operation":
    "video/api.ts takes generated types; the path comes from who asks",
};

const configs = parts.map((part) =>
  ts.getParsedCommandLineOfConfigFile(
    `${packages}/${part}/tsconfig.json`,
    {},
    { ...ts.sys, onUnRecoverableConfigFileDiagnostic() {} },
  ),
);
const files = configs.flatMap((config) => config.fileNames);
const program = ts.createProgram([...files, schemaFile], {
  ...configs[0].options,
  noEmit: true,
});
const checker = program.getTypeChecker();
const { TypeFlags, SymbolFlags } = ts;

const open = (t: any) => !!(t.flags & (TypeFlags.Any | TypeFlags.Unknown));
const nullable = (t: any) =>
  open(t) ||
  !!(t.flags & TypeFlags.Null) ||
  (t.isUnion() && t.types.some((x: any) => x.flags & TypeFlags.Null));
const optional = (symbol: any) => !!(symbol.flags & SymbolFlags.Optional);
const name = (t: any) => checker.typeToString(t);
const bare = (t: any) => checker.getNonNullableType(t);
const element = (t: any) => checker.getTypeArguments(t)[0];
const property = (t: any, key: string) => {
  const symbol = t?.getProperty?.(key);
  return symbol && checker.getTypeOfSymbol(symbol);
};

// The generated types: the answer of an operation.
const normal = (path: string) =>
  path
    .split("?")[0]!
    .replace(/\{[^}]*\}/g, "{}")
    .replace(/([^/])\{\}$/, "$1") // a query that the code adds
    .replace(/\/$/, "");
const paths = program
  .getSourceFile(schemaFile)
  .statements.find(
    (s: any) => ts.isInterfaceDeclaration(s) && s.name.text === "paths",
  );
const operations = new Map<string, any>(
  checker
    .getTypeAtLocation(paths)
    .getProperties()
    .map((p: any) => [normal(p.name), p]),
);
const noAnswer = "answers nothing";
/** The good answers of an operation, or why there is none. */
function described(method: string, path: string): any[] | string {
  const item = operations.get(path);
  const operation =
    item && property(checker.getTypeOfSymbol(item), method.toLowerCase());
  if (!operation) {
    return "no such operation";
  }
  const responses = property(bare(operation), "responses");
  const answers: any[] = [];
  for (const status of ["200", "201", "202"]) {
    const answer = property(responses, status);
    const json =
      answer &&
      property(bare(property(answer, "content") ?? answer), "application/json");
    if (json) {
      answers.push(json);
    }
  }
  return answers.length === 0 ? noAnswer : answers;
}

/** What of the hand-written type `mine` is not so in the generated one. */
function compareTypes(
  mine: any,
  theirs: any,
  at: string,
  out: Set<string>,
  depth = 0,
): void {
  mine = bare(mine);
  theirs = bare(theirs);
  if (depth > 6 || open(mine) || open(theirs) || name(theirs) === "{}") {
    return;
  }
  if (checker.isArrayType(mine)) {
    if (checker.isArrayType(theirs)) {
      compareTypes(element(mine), element(theirs), `${at}[]`, out, depth + 1);
    } else {
      out.add(`${at}: array, but ${name(theirs)}`);
    }
    return;
  }
  if (
    mine.isUnion() &&
    mine.types.some((t: any) => t.flags & TypeFlags.Object)
  ) {
    return;
  }
  if (!(mine.flags & (TypeFlags.Object | TypeFlags.Intersection))) {
    const wide = (t: any) => name(checker.getBaseTypeOfLiteralType(t));
    if (wide(mine) !== wide(theirs)) {
      out.add(`${at}: ${wide(mine)}, but ${name(theirs)}`);
    }
    return;
  }
  const any = checker.getIndexInfosOfType(theirs)[0];
  for (const p of mine.getProperties()) {
    const other = theirs.getProperty(p.name);
    if (!other) {
      if (!any) {
        out.add(`${at}.${p.name}: NOT SENT`);
      }
      continue;
    }
    const [a, b] = [checker.getTypeOfSymbol(p), checker.getTypeOfSymbol(other)];
    if (nullable(b) && !open(b) && !nullable(a)) {
      out.add(`${at}.${p.name}: may be null`);
    }
    if (optional(other) && !optional(p)) {
      out.add(`${at}.${p.name}: may be absent`);
    }
    compareTypes(a, b, `${at}.${p.name}`, out, depth + 1);
  }
}

const literal = {
  string: TypeFlags.String,
  number: TypeFlags.Number | TypeFlags.NumberLiteral,
  boolean: TypeFlags.Boolean | TypeFlags.BooleanLiteral,
};

/** What of a recorded answer does not fit the hand-written type. */
function compareValue(
  type: any,
  value: any,
  at: string,
  out: Set<string>,
  depth = 0,
): void {
  if (depth > 8 || open(type)) {
    return;
  }
  if (value === null) {
    if (!nullable(type)) {
      out.add(`${at}: null`);
    }
    return;
  }
  type = bare(type);
  if (open(type) || name(type) === "{}") {
    return;
  }
  if (Array.isArray(value)) {
    if (!checker.isArrayLikeType(type)) {
      out.add(`${at}: ${name(type)}, but an array`);
      return;
    }
    if (value.length === 0) {
      out.add(`${at}[]: empty, not compared`);
    }
    value.forEach((item) =>
      compareValue(element(type), item, `${at}[]`, out, depth + 1),
    );
    return;
  }
  const kind = typeof value;
  const kinds = type.isUnion() ? type.types : [type];
  if (kind !== "object") {
    const fits = kinds.some((t: any) =>
      t.flags & TypeFlags.StringLiteral
        ? t.value === value
        : t.flags & literal[kind as keyof typeof literal],
    );
    if (!fits) {
      out.add(
        `${at}: ${name(type)}, but ${JSON.stringify(value).slice(0, 60)}`,
      );
    }
    return;
  }
  const objects = kinds.filter(
    (t: any) => t.flags & (TypeFlags.Object | TypeFlags.Intersection),
  );
  if (objects.length === 0 || checker.isArrayType(objects[0])) {
    out.add(`${at}: ${name(type)}, but an object`);
  }
  if (objects.length !== 1) {
    return;
  }
  for (const p of objects[0].getProperties()) {
    if (p.name in value) {
      compareValue(
        checker.getTypeOfSymbol(p),
        value[p.name],
        `${at}.${p.name}`,
        out,
        depth + 1,
      );
    } else if (!optional(p)) {
      out.add(`${at}.${p.name}: NOT SENT`);
    }
  }
  const any = checker.getIndexInfosOfType(objects[0])[0];
  for (const key of any ? Object.keys(value) : []) {
    compareValue(any.type, value[key], `${at}.*`, out, depth + 1);
  }
}

// The requests in the code.

/** The texts an expression can be; what is only known when it runs is `{}`. Nothing for what is not a text of the code. */
function texts(node: any, depth = 0): string[] {
  if (!node || depth > 5) {
    return [];
  }
  if (ts.isTemplateExpression(node)) {
    return node.templateSpans.reduce(
      (all: string[], span: any) => {
        const inner = texts(span.expression, depth + 1);
        return all.flatMap((before) =>
          (inner.length === 0 ? ["{}"] : inner).map(
            (one) => before + one + span.literal.text,
          ),
        );
      },
      [node.head.text],
    );
  }
  if (ts.isConditionalExpression(node)) {
    return [node.whenTrue, node.whenFalse].flatMap((n) => texts(n, depth + 1));
  }
  const type = checker.getTypeAtLocation(node);
  const kinds = type.isUnion() ? type.types : [type];
  if (kinds.every((t: any) => t.isStringLiteral())) {
    return kinds.map((t: any) => t.value);
  }
  // `path(id)`, where `const path = (id) => `/api/v1/…``, and `path`, where `const path = `/api/v1/…``.
  const called = ts.isCallExpression(node);
  const from = checker.getSymbolAtLocation(called ? node.expression : node)
    ?.valueDeclaration?.initializer;
  if (called) {
    return from && ts.isArrowFunction(from) ? texts(from.body, depth + 1) : [];
  }
  return from && ts.isTemplateExpression(from) ? texts(from, depth + 1) : [];
}

function callIn(node: any, wanted: (called: string) => boolean): any {
  return ts.isCallExpression(node) && wanted(node.expression.getText())
    ? node
    : ts.forEachChild(node, (child: any) => callIn(child, wanted));
}

interface Request {
  type: any;
  /** The type is that of one entry of a list, see `ofEntries`. */
  items: boolean;
  methods: string[];
  paths: string[];
}

/** Helpers that give the entries of a paged list: their type is that of one entry. */
const ofEntries = /^(all|whole|readWhole|useWholeList|useNamesOf)$/i;
const verb = /^[A-Z]+$/;
/** `f<T>(method, path)` or `f<T>(path)`: the method is in the name then, or it is a GET. */
function asked(call: any, type: any): Request {
  const called = call.expression.getText().split(".").at(-1).toLowerCase();
  // `readWhole<T>(api, path)`: the client comes first.
  const from = called === "readwhole" ? 1 : 0;
  const first = texts(call.arguments[from]);
  const withMethod = first.length > 0 && first.every((t) => verb.test(t));
  return {
    type,
    items: ofEntries.test(called),
    methods: withMethod
      ? first
      : [
          called === "upload"
            ? "POST"
            : (
                /^(post|put|patch|delete)/.exec(called)?.[1] ?? "get"
              ).toUpperCase(),
        ],
    paths: texts(call.arguments[withMethod ? 1 : from]),
  };
}

const helpers =
  /^(useApiQuery|useApiMutation|call|send|get|post|put|patch|read|all|whole|readWhole|useWholeList|useNamesOf)$|\.(send|request)$/;
function requestOf(node: any): Request | undefined {
  if (ts.isCallExpression(node) && node.typeArguments?.length === 1) {
    const request = asked(node, node.typeArguments[0]);
    return helpers.test(node.expression.getText()) ||
      request.paths.some((p) => p.startsWith("/api/v1/"))
      ? request
      : undefined;
  }
  if (!ts.isAsExpression(node)) {
    return undefined;
  }
  const request =
    callIn(node.expression, (called) => /\.(request|upload)$/.test(called)) ??
    callIn(node.expression, (called) => called === "get");
  return request && !request.typeArguments
    ? asked(request, node.type)
    : undefined;
}

let compared = 0;
let wrong = 0;
const needed = new Set<string>();
for (const file of program.getSourceFiles()) {
  if (
    !parts.some((p) => file.fileName.startsWith(`${packages}/${p}/src`)) ||
    /test/.test(file.fileName)
  ) {
    continue;
  }
  const check = (
    request: Request,
    method: string,
    path: string,
    at: string,
  ) => {
    let type = checker.getTypeFromTypeNode(request.type);
    type = type.symbol?.name === "Promise" ? element(type) : type;
    const inside =
      checker.isArrayType(type) || type.objectFlags & ts.ObjectFlags.Reference
        ? checker.getTypeArguments(type)
        : [];
    if ([type, ...inside].some((t: any) => t.flags & TypeFlags.TypeParameter)) {
      return; // The helper itself; who calls it says the type.
    }
    compared++;
    const key = `${method} ${normal(path)}`;
    const answer = recorded[key];
    const out = new Set<string>();
    if (answer !== undefined) {
      compareValue(type, answer, "", out);
    } else {
      const theirs = described(method, normal(path));
      const nothing = open(type) || !!(type.flags & TypeFlags.VoidLike);
      if (typeof theirs !== "string") {
        // One type for several answers (200 or 202) fits when it fits one of them in each place.
        const each = theirs.map((answer) => {
          const items = request.items && property(bare(answer), "items");
          const found = new Set<string>();
          compareTypes(type, items ? element(items) : answer, "", found);
          return found;
        });
        for (const line of each[0]!) {
          if (each.every((found) => found.has(line))) {
            out.add(line);
          }
        }
      } else if (theirs !== noAnswer || !nothing) {
        out.add(` ${theirs}`);
      }
    }
    const faults = [...out].filter((line) => {
      const known = `${key}${line.split(": ")[0]}`;
      if (known in mayDiffer) {
        needed.add(known);
        return false;
      }
      return true;
    });
    wrong += faults.length;
    if (faults.length > 0 || everything) {
      console.log(
        `${at} ${key}${answer === undefined ? "" : " (recorded)"}${faults.length === 0 ? ": ok" : faults.map((line) => `\n    ${line}`).join("")}`,
      );
    }
  };
  const visit = (node: any): void => {
    const request = requestOf(node);
    if (request) {
      const line = file.getLineAndCharacterOfPosition(node.getStart()).line + 1;
      const at = `${file.fileName.slice(packages.length + 1)}:${line}`;
      for (const method of request.methods) {
        for (const path of request.paths.length === 0
          ? ["(a path that is not in the code here)"]
          : request.paths) {
          check(request, method, path, at);
        }
      }
    }
    ts.forEachChild(node, visit);
  };
  visit(file);
}

const spare = file ? [] : Object.keys(mayDiffer).filter((k) => !needed.has(k));
for (const known of spare) {
  console.log(`${known}\n    fits now: take it out of mayDiffer`);
}
console.log(
  `${compared} answer types written by hand compared, ${wrong} differences.`,
);
if (!file && (wrong > 0 || spare.length > 0 || compared < 200)) {
  console.log(
    "A type written by hand says something else than the API (API §5.7). Take the generated one: Schemas['…'] of @watchpoint/api-client.",
  );
  process.exitCode = 1;
}
