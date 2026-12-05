import { describe, expect, it } from "vitest";
import { busy, capabilityVariant, channelHome, isRtl, postStatusVariant, type JobPostView } from "./social";

const post = (over: Partial<JobPostView>): JobPostView =>
  ({ textStatus: "Ready", imageStatus: "Ready", status: "Draft", ...over }) as JobPostView;

describe("social helpers", () => {
  it("polls while the Worker is busy with a post", () => {
    expect(busy(post({}))).toBe(false);
    expect(busy(post({ textStatus: "Pending" }))).toBe(true);
    expect(busy(post({ imageStatus: "Pending" }))).toBe(true);
    expect(busy(post({ status: "Publishing" }))).toBe(true);
  });

  it("knows the right-to-left languages", () => {
    expect(isRtl("ar")).toBe(true);
    expect(isRtl("ckb")).toBe(true);
    expect(isRtl("en")).toBe(false);
  });

  it("maps statuses to badge variants", () => {
    expect(capabilityVariant("Api")).toBe("healthy");
    expect(capabilityVariant("ManualOnly")).toBe("degraded");
    expect(postStatusVariant("Failed")).toBe("unhealthy");
    expect(postStatusVariant("ManualPending")).toBe("degraded");
  });

  it("opens the configured page, else the network's home", () => {
    expect(channelHome("linkedin", null)).toBe("https://www.linkedin.com/");
    expect(channelHome("facebook", "https://www.facebook.com/examplepage")).toBe("https://www.facebook.com/examplepage");
  });
});
