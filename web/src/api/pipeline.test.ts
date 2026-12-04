import { describe, expect, it } from "vitest";
import { busy, formatSize, statusVariant } from "./pipeline";

describe("pipeline", () => {
  it("knows when work is queued", () => {
    expect(busy(undefined)).toBe(false);
    expect(busy({ stages: [{ kind: "attachment.scan", pending: 0, running: 0, failed: 3 }] })).toBe(false);
    expect(busy({ stages: [{ kind: "attachment.scan", pending: 1, running: 0, failed: 0 }] })).toBe(true);
    expect(busy({ stages: [{ kind: "attachment.extract", pending: 0, running: 2, failed: 0 }] })).toBe(true);
  });

  it("colours attachment states", () => {
    expect(statusVariant("Extracted")).toBe("healthy");
    expect(statusVariant("Resolved")).toBe("healthy");
    expect(statusVariant("Infected")).toBe("unhealthy");
    expect(statusVariant("Failed")).toBe("unhealthy");
    expect(statusVariant("Rejected")).toBe("degraded");
    expect(statusVariant("Pending")).toBe("neutral");
  });

  it("formats sizes", () => {
    expect(formatSize(0)).toBe("—");
    expect(formatSize(512)).toBe("512 B");
    expect(formatSize(340 * 1024)).toBe("340 KB");
    expect(formatSize(1.25 * 1024 * 1024)).toBe("1.3 MB");
  });
});
