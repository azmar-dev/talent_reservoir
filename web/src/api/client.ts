import createClient, { type Middleware } from "openapi-fetch";
import type { components, paths } from "./schema.gen";

export type Schemas = components["schemas"];

/**
 * Typed API client generated from the server's OpenAPI document (doc 08: no hand-written DTO types).
 * Same-origin cookie auth (BFF); the antiforgery token is kept in memory only and sent as a header on
 * every state-changing request.
 */
let antiforgeryToken: string | null = null;
let antiforgeryRequest: Promise<string> | null = null;
let antiforgeryGeneration = 0; // bumped on sign-in changes: a token fetched before one is discarded

async function getAntiforgeryToken(): Promise<string> {
  if (antiforgeryToken) return antiforgeryToken;
  const generation = antiforgeryGeneration;
  antiforgeryRequest ??= fetch("/api/antiforgery", { credentials: "same-origin", headers: { Accept: "application/json" } })
    .then(async (res) => {
      if (!res.ok) throw new ApiError(res.status, "antiforgery", "Could not start a secure session.");
      const body = (await res.json()) as Schemas["AntiforgeryToken"];
      if (generation === antiforgeryGeneration) antiforgeryToken = body.token;
      return body.token;
    })
    .finally(() => {
      antiforgeryRequest = null;
    });
  return antiforgeryRequest;
}

/** Tokens are bound to the signed-in user: drop the cached one whenever that changes. */
export function resetAntiforgery() {
  antiforgeryGeneration++;
  antiforgeryToken = null;
  antiforgeryRequest = null;
}

const SAFE = new Set(["GET", "HEAD", "OPTIONS"]);

const antiforgery: Middleware = {
  async onRequest({ request }) {
    if (SAFE.has(request.method)) return request;
    request.headers.set("X-XSRF-TOKEN", await getAntiforgeryToken());
    return request;
  },
};

// Same origin as the page (BFF). An absolute base also lets the client run under test runners.
export const api = createClient<paths>({
  baseUrl: globalThis.location?.origin ?? "",
  credentials: "same-origin",
  fetch: (request) => globalThis.fetch(request), // looked up per call (lets tests stub it)
});
api.use(antiforgery);

export class ApiError extends Error {
  constructor(
    readonly status: number,
    readonly code: string | undefined,
    message: string,
    readonly fieldErrors: Record<string, string[]> = {},
  ) {
    super(message);
    this.name = "ApiError";
  }
}

interface ProblemBody {
  title?: string;
  detail?: string;
  code?: string;
  errors?: Record<string, string[]>;
}

function toCamel(key: string) {
  return key
    .split(".")
    .map((part) => part.charAt(0).toLowerCase() + part.slice(1))
    .join(".");
}

export function toApiError(status: number, body: unknown): ApiError {
  const problem = (body ?? {}) as ProblemBody;
  const fieldErrors: Record<string, string[]> = {};
  for (const [k, v] of Object.entries(problem.errors ?? {})) fieldErrors[toCamel(k)] = v;
  const firstFieldError = Object.values(fieldErrors)[0]?.[0];
  const message =
    problem.detail ?? firstFieldError ?? (status === 429 ? "Too many attempts. Wait a minute and try again." : (problem.title ?? `Request failed (${status}).`));
  return new ApiError(status, problem.code ?? (status === 429 ? "rate_limited" : undefined), message, fieldErrors);
}

/** Unwraps an openapi-fetch result: returns data or throws ApiError. Retries once on a stale antiforgery token. */
export async function call<T>(
  request: () => Promise<{ data?: T; error?: unknown; response: Response }>,
): Promise<T> {
  let result = await request();
  if (!result.response.ok) {
    const err = toApiError(result.response.status, result.error);
    if (err.code === "antiforgery") {
      resetAntiforgery();
      result = await request();
    }
  }
  if (!result.response.ok) throw toApiError(result.response.status, result.error);
  return result.data as T;
}

/**
 * Sends a file as the raw request body (branding images): the server stores the bytes without parsing
 * a multipart form. Same antiforgery handling as `call`.
 */
export async function uploadFile<T>(path: string, file: Blob): Promise<T> {
  const send = async () =>
    globalThis.fetch(path, {
      method: "POST",
      credentials: "same-origin",
      headers: { "Content-Type": file.type || "application/octet-stream", "X-XSRF-TOKEN": await getAntiforgeryToken() },
      body: file,
    });
  let res = await send();
  if (!res.ok) {
    let body: unknown = await res.json().catch(() => undefined);
    let err = toApiError(res.status, body);
    if (err.code === "antiforgery") {
      resetAntiforgery();
      res = await send();
      if (res.ok) return (await res.json()) as T;
      body = await res.json().catch(() => undefined);
      err = toApiError(res.status, body);
    }
    throw err;
  }
  return (await res.json()) as T;
}
