import { describe, expect, it } from "vitest";
import { creationOptions, fromBase64Url, passkeysSupported, requestOptions, toBase64Url } from "./webauthn";

describe("webauthn helpers", () => {
  it("round-trips base64url without padding", () => {
    for (const bytes of [[], [0], [251, 255], [1, 2, 3, 4, 5]]) {
      const encoded = toBase64Url(new Uint8Array(bytes));
      expect(encoded).not.toMatch(/[+/=]/);
      expect([...new Uint8Array(fromBase64Url(encoded))]).toEqual(bytes);
    }
    expect(toBase64Url(new Uint8Array([251, 255]))).toBe("-_8");
  });

  it("turns the server's JSON options into binary fields", () => {
    const create = creationOptions({
      challenge: "AQID",
      rp: { id: "talent.test", name: "Talent Reservoir" },
      user: { id: "BAU", name: "a@example.test", displayName: "A" },
      pubKeyCredParams: [{ type: "public-key", alg: -7 }],
      excludeCredentials: [{ type: "public-key", id: "Bg" }],
    });
    expect([...new Uint8Array(create.challenge as ArrayBuffer)]).toEqual([1, 2, 3]);
    expect([...new Uint8Array(create.user.id as ArrayBuffer)]).toEqual([4, 5]);
    expect([...new Uint8Array(create.excludeCredentials![0]!.id as ArrayBuffer)]).toEqual([6]);
    expect(create.rp.id).toBe("talent.test");

    const get = requestOptions({ challenge: "AQID", rpId: "talent.test" });
    expect(get.allowCredentials).toBeUndefined();
    expect(get.rpId).toBe("talent.test");
  });

  it("is not offered at an IP address", () => {
    expect(passkeysSupported("127.0.0.1")).toBe(false);
    expect(passkeysSupported("::1")).toBe(false);
  });
});
