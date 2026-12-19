import { Ajv, type ErrorObject, type ValidateFunction } from 'ajv';
import type { Problem } from '../shared/configApi.ts';
import type { ObjectSchema } from '../shared/objectTypes.ts';

/** A client-side validation message: JSON pointer, translation key (namespace `app`) and its arguments. */
export interface ClientProblem {
  path: string;
  key: string;
  args: Record<string, unknown>;
}

const ajv = new Ajv({ allErrors: true, strict: false, validateFormats: false });
const compiled = new WeakMap<ObjectSchema, ValidateFunction>();

const keywords = new Set(['required', 'type', 'minimum', 'maximum', 'minLength', 'maxLength', 'enum', 'pattern']);

function pathOf(error: ErrorObject): string {
  if (error.keyword === 'required') {
    return `${error.instancePath}/${String((error.params as { missingProperty: string }).missingProperty)}`;
  }
  return error.instancePath;
}

/**
 * Validates a document with Ajv against the type's JSON Schema (UIF §6): immediate feedback in the form, translated
 * through `config.validation.<keyword>`; the server's problems stay the authority.
 */
export function validateClient(schema: ObjectSchema | undefined, value: Record<string, unknown>): ClientProblem[] {
  if (schema === undefined) {
    return [];
  }
  let validate = compiled.get(schema);
  if (validate === undefined) {
    validate = ajv.compile(schema);
    compiled.set(schema, validate);
  }
  if (validate(value)) {
    return [];
  }
  return (validate.errors ?? []).map((error) => ({
    path: pathOf(error),
    key: `config.validation.${keywords.has(error.keyword) ? error.keyword : 'invalid'}`,
    args: { ...(error.params as Record<string, unknown>) },
  }));
}

/**
 * Field messages by JSON pointer: client messages first, server problems over them (the server is the authority,
 * UIF §6). `text` translates each.
 */
export function mergeProblems(
  client: readonly ClientProblem[],
  server: readonly Problem[],
  clientText: (problem: ClientProblem) => string,
  serverText: (problem: Problem) => string,
): Record<string, string> {
  const fields: Record<string, string> = {};
  for (const problem of client) {
    fields[problem.path] ??= clientText(problem);
  }
  for (const problem of server) {
    if (problem.path !== null && problem.path !== undefined && problem.path !== '') {
      fields[problem.path] = serverText(problem);
    }
  }
  return fields;
}
