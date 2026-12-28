/**
 * Compares the answer types that the two UIs write by hand with what the node sends: with answers recorded from a node
 * (record.spec.ts beside this file), or, for an operation that was not recorded, with the generated types of the API.
 *
 *   node tools/answer-types/compare.mts [answers.json]        (Node 24, after `pnpm install` in src/ui)
 *
 * One line for each request in the code, and under it what does not fit. "NOT SENT" is a name the node does not know. Not a check yet:
 * it finds requests by how they are written (useApiQuery, useApiMutation, `api.request(…) as T`, `get(…)).data as T`,
 * `api.send<T>(…)`, `call<T>(…)`, `get<T>(…)`).
 */
import { readFileSync } from "node:fs";
import { createRequire } from "node:module";
import { resolve } from "node:path";

const ui = resolve(import.meta.dirname, "../../src/ui");
const ts = createRequire(`${ui}/package.json`)("typescript");
const packages = `${ui}/packages`;
const parts = ["operation", "configuration"];
const schemaFile = `${ui}/packages/api-client/src/generated/schema.d.ts`;
const recorded: Record<string, any> = process.argv[2]
  ? JSON.parse(readFileSync(process.argv[2], "utf8"))
  : {};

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
function described(method: string, path: string): any {
  const item = operations.get(path);
  const operation =
    item && property(checker.getTypeOfSymbol(item), method.toLowerCase());
  if (!operation) {
    return "no such operation";
  }
  const responses = property(bare(operation), "responses");
  for (const status of ["200", "201", "202"]) {
    const answer = property(responses, status);
    const json =
      answer &&
      property(bare(property(answer, "content") ?? answer), "application/json");
    if (json) {
      return json;
    }
  }
  return "the API does not say what it answers";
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
  if (depth > 6 || open(mine) || open(theirs) || name(theirs) === '{}') {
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
function text(node: any): string | undefined {
  if (node && ts.isTemplateExpression(node)) {
    return node.templateSpans.reduce(
      (all: string, span: any) =>
        all + (text(span.expression) ?? "{}") + span.literal.text,
      node.head.text,
    );
  }
  // `path(id)`, where `const path = (id) => `/api/v1/…``.
  if (node && ts.isCallExpression(node)) {
    const called = checker.getSymbolAtLocation(node.expression)
      ?.valueDeclaration?.initializer;
    return called && ts.isArrowFunction(called) ? text(called.body) : undefined;
  }
  const type = node && checker.getTypeAtLocation(node);
  return type?.isStringLiteral() ? type.value : undefined;
}
function callIn(node: any, wanted: (called: string) => boolean): any {
  return ts.isCallExpression(node) && wanted(node.expression.getText())
    ? node
    : ts.forEachChild(node, (child: any) => callIn(child, wanted));
}
function requestOf(
  node: any,
): { type: any; method: string; path: string | undefined } | undefined {
  if (ts.isCallExpression(node) && node.typeArguments) {
    const called = node.expression.getText();
    const [type] = node.typeArguments;
    return called === "useApiQuery"
      ? { type, method: "GET", path: text(node.arguments[0]) }
      : called === "useApiMutation"
        ? {
            type,
            method: text(node.arguments[0]) ?? "?",
            path: text(node.arguments[1]),
          }
        : called === "call" || called.endsWith(".send")
          ? {
              type,
              method: text(node.arguments[0]) ?? "?",
              path: text(node.arguments[1]),
            }
          : called === "get"
            ? { type, method: "GET", path: text(node.arguments[0]) }
            : undefined;
  }
  if (!ts.isAsExpression(node)) {
    return undefined;
  }
  const request = callIn(node.expression, (called) =>
    called.endsWith(".request"),
  );
  if (request) {
    return {
      type: node.type,
      method: text(request.arguments[0]) ?? "?",
      path: text(request.arguments[1]),
    };
  }
  const get = callIn(node.expression, (called) => called === "get");
  return (
    get && { type: node.type, method: "GET", path: text(get.arguments[0]) }
  );
}

for (const file of program.getSourceFiles()) {
  if (
    !parts.some((p) => file.fileName.startsWith(`${packages}/${p}/src`)) ||
    file.fileName.includes("test")
  ) {
    continue;
  }
  const visit = (node: any): void => {
    const request = requestOf(node);
    if (request) {
      const line = file.getLineAndCharacterOfPosition(node.getStart()).line + 1;
      const where = `${file.fileName.slice(packages.length + 1).replace("/src", "")}:${line} ${request.method} ${request.path ?? "(the path is not in the code here)"}`;
      let type = checker.getTypeFromTypeNode(request.type);
      type = type.symbol?.name === "Promise" ? element(type) : type;
      const path = normal(request.path ?? "");
      const answer = recorded[`${request.method} ${path}`];
      const out = new Set<string>();
      const theirs =
        answer === undefined ? described(request.method, path) : undefined;
      if (answer !== undefined) {
        compareValue(type, answer, "", out);
      } else if (typeof theirs === "string") {
        out.add(theirs);
      } else {
        compareTypes(type, theirs, "", out);
      }
      console.log(
        `${where}${answer === undefined ? "" : " (recorded)"}${out.size === 0 ? ": ok" : [...out].map((line) => `\n    ${line}`).join("")}`,
      );
    }
    ts.forEachChild(node, visit);
  };
  visit(file);
}
