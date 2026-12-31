/** A per-field validation problem (RFC 9457 `errors[]`, spec API §5.4). */
export interface FieldError {
  /** JSON pointer of the offending field, e.g. `/name`. */
  readonly path: string;
  readonly code: string;
  readonly args: Readonly<Record<string, unknown>>;
}

/** A non-2xx answer carrying problem details (spec UIC §4). */
export class ApiError extends Error {
  readonly status: number;
  /** Stable error code, e.g. `identity.token.expired`; the translation key is `errors.<code>`. */
  readonly code: string;
  readonly messageKey: string;
  readonly args: Readonly<Record<string, unknown>>;
  readonly fieldErrors: readonly FieldError[];
  readonly traceId: string | undefined;
  /** The parsed answer body: some failures answer more than problem details (e.g. the 422 of an invalid package). */
  readonly body: unknown;

  constructor(init: {
    status: number;
    code: string;
    messageKey?: string;
    args?: Readonly<Record<string, unknown>>;
    fieldErrors?: readonly FieldError[];
    traceId?: string;
    body?: unknown;
  }) {
    super(init.code);
    this.name = 'ApiError';
    this.status = init.status;
    this.code = init.code;
    this.messageKey = init.messageKey ?? init.code;
    this.args = init.args ?? {};
    this.fieldErrors = init.fieldErrors ?? [];
    this.traceId = init.traceId;
    this.body = init.body;
  }
}

/** The request never produced an HTTP answer (offline, DNS, connection reset). */
export class NetworkError extends Error {
  constructor(message: string, options?: { cause?: unknown }) {
    super(message, options);
    this.name = 'NetworkError';
  }
}

interface LooseObject {
  readonly code?: unknown;
  readonly messageKey?: unknown;
  readonly args?: unknown;
  readonly errors?: unknown;
  readonly traceId?: unknown;
  readonly path?: unknown;
}

function asRecord(value: unknown): LooseObject {
  return typeof value === 'object' && value !== null && !Array.isArray(value) ? (value as LooseObject) : {};
}

function asArgs(value: unknown): Readonly<Record<string, unknown>> {
  return typeof value === 'object' && value !== null && !Array.isArray(value) ? (value as Record<string, unknown>) : {};
}

/** A fault without a code comes from something between, e.g. a proxy: nobody knows whether the node did what was asked. */
function codeWithoutProblem(status: number): string {
  return status >= 500 ? 'common.no_answer' : `http.${status}`;
}

/** Builds an {@link ApiError} from a problem-details body; tolerates bodies that are not problem details. */
export function apiErrorFromProblem(status: number, body: unknown): ApiError {
  const problem = asRecord(body);
  const errors = Array.isArray(problem.errors) ? problem.errors : [];
  return new ApiError({
    status,
    body,
    code: typeof problem.code === 'string' ? problem.code : codeWithoutProblem(status),
    ...(typeof problem.messageKey === 'string' ? { messageKey: problem.messageKey } : {}),
    args: asArgs(problem.args),
    fieldErrors: errors.map((entry) => {
      const field = asRecord(entry);
      return {
        path: typeof field.path === 'string' ? field.path : '',
        code: typeof field.code === 'string' ? field.code : '',
        args: asArgs(field.args),
      };
    }),
    ...(typeof problem.traceId === 'string' ? { traceId: problem.traceId } : {}),
  });
}

/** Reads the (possibly empty or non-JSON) body of a failed response into an {@link ApiError}. */
export async function apiErrorFromResponse(response: Response): Promise<ApiError> {
  let body: unknown;
  try {
    body = JSON.parse(await response.text());
  } catch {
    body = undefined;
  }
  return apiErrorFromProblem(response.status, body);
}
