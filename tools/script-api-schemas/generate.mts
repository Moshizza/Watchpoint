/**
 * Makes the JSON Schemas the node checks the calls of scripts with (spec SCR §7) from the declarations of the script API.
 *
 *   node tools/script-api-schemas/generate.mts [--check]        (Node 24, after `pnpm install` in the root folder)
 *
 * It reads `types/script-api/watchpoint.d.ts` and writes `types/script-api/schemas.json`: for each call (`devices.get`) and each
 * trigger (`event`) the schema of its list of arguments. `--check` writes nothing and fails when the file is not up to date, or when
 * the declarations or the examples beside this file have an error; it is part of `pnpm run typecheck`.
 *
 * - A member is a call when it returns a promise; the others (`time.now`, `log.info`) stay inside the script host. The methods of
 *   `Device` become `device.<name>` with the device as first argument.
 * - An argument that may be left out may be null too: that is how it arrives when a later one is there.
 * - An object of the caller's own refuses members it does not know. One that the API itself gave out (all members `readonly`) may
 *   have more than is asked for.
 * - The tags `@integer`, `@minimum`, `@maximum`, `@minLength`, `@maxLength`, `@maxItems` and `@pattern` go where they can: a length to
 *   the texts, a number of entries to the lists.
 */
import { readFileSync, writeFileSync } from "node:fs";
import { createRequire } from "node:module";
import { resolve } from "node:path";
import type * as TypeScript from "typescript";

type Schema = Record<string, unknown>;

const root = resolve(import.meta.dirname, "../..");
const ts: typeof TypeScript = createRequire(`${root}/src/ui/package.json`)("typescript");
const source = `${root}/types/script-api/watchpoint.d.ts`;
const target = `${root}/types/script-api/schemas.json`;
const here = import.meta.dirname;

const compile = (...files: string[]): TypeScript.Program =>
  ts.createProgram([source, ...files], {
    strict: true,
    noEmit: true,
    target: ts.ScriptTarget.ES2022,
    module: ts.ModuleKind.ESNext,
    moduleResolution: ts.ModuleResolutionKind.Bundler,
    lib: ["lib.es2022.d.ts"],
    types: [],
  });
const program = compile(`${here}/examples.ts`);
// The names of a site are filled in for the whole program, so they are looked at on their own.
const problems = [program, compile(`${here}/examples.site.ts`)].flatMap((p) => ts.getPreEmitDiagnostics(p));
if (problems.length > 0) {
  console.error(
    ts.formatDiagnostics(problems, { getCanonicalFileName: (f) => f, getCurrentDirectory: () => root, getNewLine: () => "\n" }),
  );
  process.exit(1);
}

const checker = program.getTypeChecker();
const api = checker.getAmbientModules().find((m) => m.name === '"watchpoint"')!;
const members = new Map(checker.getExportsOfModule(api).map((s) => [s.name, s]));

/** In .NET a `$` also fits before a line break at the end. */
const ended = (pattern: string): string => pattern.replace(/\$$/, "$(?!\\n)");
const uuid = ended("^[0-9a-fA-F]{8}(-[0-9a-fA-F]{4}){3}-[0-9a-fA-F]{12}$");

/** The constraints in a text of a doc comment. */
function constraints(text: string): Schema {
  const found: Schema = {};
  for (const [, name, value] of text.matchAll(/@(integer|minimum|maximum|minLength|maxLength|maxItems|pattern)\b(?:[ \t]+([^\s*@]\S*))?/g)) {
    if (name === "integer") found.type = "integer";
    else if (value === undefined) throw new Error(`@${name} has no value: ${text}`);
    else found[name] = name === "pattern" ? ended(value) : Number(value);
  }
  return found;
}

const comment = (node: TypeScript.Node | undefined): string =>
  node === undefined ? "" : ts.getJSDocCommentsAndTags(node).filter(ts.isJSDoc).map((d) => d.getText()).join("\n");

/** What a doc comment says about one parameter: from its `@param` to the next one or to another kind of tag. */
function parameter(node: TypeScript.Node, name: string): string {
  const text = new RegExp(`@param ${name}\\b([\\s\\S]*?)(?=@param|@i18n|@example|\\*/)`).exec(comment(node));
  return text?.[1] ?? "";
}

const own = new Map<string, string[]>([
  ["string", ["minLength", "maxLength", "pattern"]],
  ["number", ["type", "minimum", "maximum"]],
  ["array", ["maxItems"]],
]);

function constrained(schema: Schema, limits: Schema): Schema {
  if (Array.isArray(schema.anyOf)) return { ...schema, anyOf: schema.anyOf.map((s) => constrained(s as Schema, limits)) };
  const mine = own.get(String(schema.type)) ?? [];
  return schema.enum || schema.const !== undefined
    ? schema
    : { ...schema, ...Object.fromEntries(Object.entries(limits).filter(([k]) => mine.includes(k))) };
}

function union(all: Schema[]): Schema {
  const texts = all.filter((s) => s.const !== undefined);
  const rest = all.filter((s) => s.const === undefined);
  const list = texts.length === 0 ? rest : [{ enum: texts.map((s) => s.const).sort() }, ...rest];
  const once = [...new Map(list.map((s) => [JSON.stringify(s), s])).values()];
  return once.length === 1 ? once[0]! : { anyOf: once };
}

function schemaOf(type: TypeScript.Type, where: string): Schema {
  const alias = type.aliasSymbol?.name;
  if (alias === "Json") return {};
  if (type.flags & ts.TypeFlags.TypeParameter) return schemaOf(checker.getBaseConstraintOfType(type) ?? type, where);
  if (type.flags & ts.TypeFlags.StringLiteral) return { const: (type as TypeScript.StringLiteralType).value };
  if (type.flags & ts.TypeFlags.TemplateLiteral) return { type: "string", pattern: uuid };
  if (type.flags & ts.TypeFlags.String) return { type: "string" };
  if (type.flags & ts.TypeFlags.Number) return { type: "number" };
  if (type.flags & ts.TypeFlags.Boolean) return { type: "boolean" };
  if (type.flags & ts.TypeFlags.Null) return { type: "null" };
  if (type.isUnion()) {
    // A boolean is a union of its two values.
    const parts = type.types.filter((t) => !(t.flags & ts.TypeFlags.Undefined));
    const other = parts.filter((t) => !(t.flags & ts.TypeFlags.BooleanLiteral)).map((t) => schemaOf(t, where));
    return union(other.length < parts.length ? [{ type: "boolean" }, ...other] : other);
  }
  if (checker.isArrayType(type)) {
    return { type: "array", items: schemaOf(checker.getTypeArguments(type as TypeScript.TypeReference)[0]!, where) };
  }
  if (type.symbol?.name === "Date") return { type: "string" };
  if (type.flags & ts.TypeFlags.Object) {
    const index = checker.getIndexInfoOfType(type, ts.IndexKind.String);
    if (index) {
      const values = schemaOf(index.type, where);
      return Object.keys(values).length === 0 ? { type: "object" } : { type: "object", additionalProperties: values };
    }

    const fields = type.getProperties();
    const properties: Schema = {};
    for (const field of fields) {
      const declaration = field.valueDeclaration!;
      properties[field.name] = constrained(
        schemaOf(checker.getTypeOfSymbolAtLocation(field, declaration), `${where}.${field.name}`),
        constraints(comment(declaration)),
      );
    }
    const required = fields.filter((f) => !(f.flags & ts.SymbolFlags.Optional)).map((f) => f.name);
    const given = fields.length > 0 && fields.every((f) => ts.getCombinedModifierFlags(f.valueDeclaration!) & ts.ModifierFlags.Readonly);
    return { type: "object", properties, ...(required.length > 0 && { required }), ...(!given && { additionalProperties: false }) };
  }
  throw new Error(`${where}: no schema for ${checker.typeToString(type)}`);
}

/** The schema of the list of arguments. */
function argumentsOf(signature: TypeScript.Signature, where: string, before: Schema[] = [], without = 0): Schema {
  const declared = signature.getParameters();
  const parameters = declared.slice(0, declared.length - without);
  let least = before.length;
  const items = [...before];
  for (const p of parameters) {
    const declaration = p.valueDeclaration as TypeScript.ParameterDeclaration;
    const schema = constrained(
      schemaOf(checker.getTypeOfSymbolAtLocation(p, declaration), `${where}(${p.name})`),
      constraints(parameter(declaration.parent, p.name)),
    );
    const optional = checker.isOptionalParameter(declaration);
    if (!optional) least = items.length + 1;
    items.push(optional && Object.keys(schema).length > 0 ? union([schema, { type: "null" }]) : schema);
  }
  // Without `prefixItems` an empty list would be no schema.
  return { type: "array", ...(items.length > 0 && { prefixItems: items }), maxItems: items.length, minItems: least };
}

const callable = (owner: TypeScript.Type): [string, TypeScript.Signature][] =>
  owner.getProperties().flatMap((m): [string, TypeScript.Signature][] => {
    const signature = checker.getTypeOfSymbolAtLocation(m, m.valueDeclaration!).getCallSignatures()[0];
    return signature ? [[m.name, signature]] : [];
  });
const isPromise = (s: TypeScript.Signature): boolean => s.getReturnType().symbol?.name === "Promise";

const methods: Schema = {};
const triggers: Schema = {};
for (const [name, symbol] of members) {
  if (!(symbol.flags & ts.SymbolFlags.Variable)) continue;
  for (const [member, signature] of callable(checker.getTypeOfSymbolAtLocation(symbol, symbol.valueDeclaration!))) {
    if (name === "on") triggers[member] = argumentsOf(signature, `on.${member}`, [], 1);
    else if (isPromise(signature)) methods[`${name}.${member}`] = argumentsOf(signature, `${name}.${member}`);
  }
}
const device = schemaOf(checker.getDeclaredTypeOfSymbol(members.get("DeviceRef")!), "DeviceRef");
for (const [member, signature] of callable(checker.getDeclaredTypeOfSymbol(members.get("Device")!))) {
  methods[`device.${member}`] = argumentsOf(signature, `device.${member}`, [device]);
}

const sorted = (o: Schema): Schema => Object.fromEntries(Object.entries(o).sort(([a], [b]) => (a < b ? -1 : 1)));
const text = `${JSON.stringify(
  { $comment: "Made by tools/script-api-schemas/generate.mts from watchpoint.d.ts. Do not edit.", methods: sorted(methods), triggers: sorted(triggers) },
  null,
  2,
)}\n`;
if (!process.argv.includes("--check")) {
  writeFileSync(target, text);
} else if (readFileSync(target, "utf8") !== text) {
  console.error("types/script-api/schemas.json is not up to date: node tools/script-api-schemas/generate.mts");
  process.exit(1);
}
