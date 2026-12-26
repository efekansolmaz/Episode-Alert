import type { ProblemDetails } from "@episodealert/shared-types";

const STATUS_CODES: Record<number, string> = {
  400: "validation_failed",
  401: "unauthorized",
  403: "forbidden",
  404: "not_found",
  409: "conflict",
  429: "rate_limited",
  502: "provider_unavailable",
  503: "provider_unavailable",
  500: "internal_error",
};

/** Error thrown for any non-2xx API response (parsed from RFC 7807 Problem Details) or network failure. */
export class ApiError extends Error {
  readonly status: number;
  readonly code: string;
  readonly title: string | undefined;
  readonly detail: string | undefined;
  readonly errors: Record<string, string[]>;
  readonly traceId: string | undefined;
  readonly retryAfter: number | undefined;

  constructor(status: number, problem: ProblemDetails = {}, retryAfter?: number) {
    const code = problem.code ?? STATUS_CODES[status] ?? (status === 0 ? "network_error" : "internal_error");
    super(problem.detail ?? problem.title ?? `Request failed with status ${status}`);
    this.name = "ApiError";
    this.status = status;
    this.code = code;
    this.title = problem.title;
    this.detail = problem.detail;
    this.errors = problem.errors ?? {};
    this.traceId = problem.traceId;
    this.retryAfter = retryAfter;
  }

  /** First validation message for a field (case-insensitive key match). */
  fieldError(field: string): string | undefined {
    const key = Object.keys(this.errors).find((k) => k.toLowerCase() === field.toLowerCase());
    return key ? this.errors[key]?.[0] : undefined;
  }

  static isApiError(value: unknown): value is ApiError {
    return value instanceof ApiError;
  }
}

export function isApiError(value: unknown, code?: string): value is ApiError {
  return value instanceof ApiError && (code === undefined || value.code === code);
}
