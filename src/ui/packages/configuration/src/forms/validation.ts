import type { Problem } from '../shared/configApi.ts';
import type { ObjectSchema } from '../shared/objectTypes.ts';

/** A client-side validation message: JSON pointer, translation key (namespace `app`) and its arguments. */
export interface ClientProblem {
  path: string;
  key: string;
  args: Record<string, unknown>;
}

/** The keywords of the schemas of our documents and of the settings of packages (SCM §4); other keywords are left to the server. */
interface Rules {
  type?: string | string[];
  enum?: unknown[];
  minimum?: number;
  maximum?: number;
  minLength?: number;
  maxLength?: number;
  pattern?: string;
  minItems?: number;
  maxItems?: number;
  items?: Rules;
  required?: string[];
  properties?: Record<string, Rules>;
}

const isRecord = (value: unknown): value is Record<string, unknown> =>
  typeof value === 'object' && value !== null && !Array.isArray(value);

const hasType = (value: unknown, type: string): boolean => {
  switch (type) {
    case 'object':
      return isRecord(value);
    case 'array':
      return Array.isArray(value);
    case 'null':
      return value === null;
    case 'integer':
      return Number.isInteger(value);
    case 'number':
      return typeof value === 'number' && Number.isFinite(value);
    default:
      return typeof value === type;
  }
};

/** A pattern of a package that is no valid expression here is left to the server: it must not take the editor down. */
const matches = (pattern: string, value: string): boolean => {
  try {
    return new RegExp(pattern, 'u').test(value);
  } catch {
    return true;
  }
};

const token = (name: string) => name.replaceAll('~', '~0').replaceAll('/', '~1');

function* problemsOf(rules: Rules, value: unknown, path: string): Generator<ClientProblem> {
  const problem = (keyword: string, args: Record<string, unknown> = {}, at = path): ClientProblem => ({
    path: at,
    key: `config.validation.${keyword}`,
    args,
  });
  const types = rules.type === undefined ? [] : [rules.type].flat();
  if (types.length > 0 && !types.some((type) => hasType(value, type))) {
    yield problem('type', { type: types.join(', ') });
    return;
  }
  if (rules.enum?.some((allowed) => JSON.stringify(allowed) === JSON.stringify(value)) === false) {
    yield problem('enum');
  }
  if (typeof value === 'number') {
    if (rules.minimum !== undefined && value < rules.minimum) {
      yield problem('minimum', { limit: rules.minimum });
    }
    if (rules.maximum !== undefined && value > rules.maximum) {
      yield problem('maximum', { limit: rules.maximum });
    }
  } else if (typeof value === 'string') {
    // Characters as people count them, not UTF-16 units.
    const length = [...value].length;
    if (rules.minLength !== undefined && length < rules.minLength) {
      yield problem('minLength', { limit: rules.minLength });
    }
    if (rules.maxLength !== undefined && length > rules.maxLength) {
      yield problem('maxLength', { limit: rules.maxLength });
    }
    if (rules.pattern !== undefined && !matches(rules.pattern, value)) {
      yield problem('pattern');
    }
  } else if (Array.isArray(value)) {
    if (value.length < (rules.minItems ?? 0) || value.length > (rules.maxItems ?? Infinity)) {
      yield problem('invalid');
    }
    if (rules.items !== undefined) {
      for (const [index, item] of value.entries()) {
        yield* problemsOf(rules.items, item, `${path}/${index}`);
      }
    }
  } else if (isRecord(value)) {
    // The server writes a member without a value as `null`: nothing was entered.
    const isEmpty = (name: string) => value[name] === undefined || value[name] === null;
    for (const name of rules.required ?? []) {
      if (isEmpty(name)) {
        yield problem('required', {}, `${path}/${token(name)}`);
      }
    }
    for (const [name, child] of Object.entries(rules.properties ?? {})) {
      if (!isEmpty(name)) {
        yield* problemsOf(child, value[name], `${path}/${token(name)}`);
      }
    }
  }
}

/**
 * Validates a document against the type's JSON Schema (UIF §6): immediate feedback in the form, translated through
 * `config.validation.<keyword>`; the server's problems stay the authority. The schema is interpreted, not compiled: the
 * page's Content-Security-Policy allows no generated code (`script-src 'self'`, DSK §8), which rules out Ajv.
 */
export function validateClient(schema: ObjectSchema | undefined, value: Record<string, unknown>): ClientProblem[] {
  return schema === undefined ? [] : [...problemsOf(schema as Rules, value, '')];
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
