import { describe, expect, it } from "vitest";
import { fileToBase64, syncState, testVariant } from "./mail-sources";

describe("mail sources", () => {
  it("encodes files as plain base64", async () => {
    const bytes = new Uint8Array(70_000).map((_, i) => i % 256);
    const b64 = await fileToBase64(new Blob([bytes]));
    expect(Uint8Array.from(atob(b64), (c) => c.charCodeAt(0))).toEqual(bytes);
  });

  it("describes sync and test states", () => {
    expect(syncState({ enabled: false, lastError: "x", lastSuccessAt: null })).toBe("off");
    expect(syncState({ enabled: true, lastError: "denied", lastSuccessAt: "2026-12-04T00:00:00Z" })).toBe("error");
    expect(syncState({ enabled: true, lastError: null, lastSuccessAt: null })).toBe("waiting");
    expect(syncState({ enabled: true, lastError: null, lastSuccessAt: "2026-12-04T00:00:00Z" })).toBe("ok");
    expect(testVariant("Failed")).toBe("unhealthy");
    expect(testVariant("Succeeded")).toBe("healthy");
  });
});
