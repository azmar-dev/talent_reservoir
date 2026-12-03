import { afterEach, describe, expect, it, vi } from "vitest";
import { readFragment } from "./auth";
import { api, call, resetAntiforgery, toApiError } from "./client";

describe("toApiError", () => {
  it("maps validation problems to camelCase fields", () => {
    const e = toApiError(400, { title: "One or more validation errors occurred.", errors: { Password: ["Too short."], "Settings.JobCodePrefix": ["Bad."] } });
    expect(e.fieldErrors).toEqual({ password: ["Too short."], "settings.jobCodePrefix": ["Bad."] });
    expect(e.message).toBe("Too short.");
  });
  it("keeps the problem code and detail", () => {
    const e = toApiError(403, { code: "step_up_required", detail: "Confirm it's you." });
    expect(e.code).toBe("step_up_required");
    expect(e.message).toBe("Confirm it's you.");
  });
  it("names rate limiting", () => {
    expect(toApiError(429, undefined).code).toBe("rate_limited");
  });
});

describe("readFragment", () => {
  it("decodes link parameters", () => {
    expect(readFragment("#uid=1&email=a%2Bb%40example.test&token=x_y-z")).toEqual({ uid: "1", email: "a+b@example.test", token: "x_y-z" });
  });
});

describe("antiforgery", () => {
  afterEach(() => {
    vi.unstubAllGlobals();
    resetAntiforgery();
  });

  it("sends the token header on state-changing requests only", async () => {
    const seen: { method: string; url: string; token: string | null }[] = [];
    vi.stubGlobal(
      "fetch",
      vi.fn(async (input: Request | string) => {
        const req = input instanceof Request ? input : new Request(new URL(input, "http://localhost"));
        seen.push({ method: req.method, url: new URL(req.url).pathname, token: req.headers.get("X-XSRF-TOKEN") });
        if (new URL(req.url).pathname === "/api/antiforgery")
          return new Response(JSON.stringify({ token: "tok-1", headerName: "X-XSRF-TOKEN" }), { status: 200, headers: { "Content-Type": "application/json" } });
        return new Response(JSON.stringify({ status: "TwoFactorRequired" }), { status: 200, headers: { "Content-Type": "application/json" } });
      }),
    );
    await call(() => api.POST("/api/auth/login", { body: { email: "a@example.test", password: "x" } }));
    await call(() => api.GET("/api/system/info"));
    expect(seen.find((s) => s.url === "/api/auth/login")?.token).toBe("tok-1");
    expect(seen.find((s) => s.url === "/api/system/info")?.token).toBeNull();
  });
});
