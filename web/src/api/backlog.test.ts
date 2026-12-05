import { describe, expect, it } from "vitest";
import { roughDuration, timeSpanSeconds, titleCase } from "./backlog";

const t = (key: string, o?: Record<string, unknown>) => `${key}${o ? JSON.stringify(o) : ""}`;

describe("backlog helpers", () => {
  it("reads .NET time spans", () => {
    expect(timeSpanSeconds("00:01:20")).toBe(80);
    expect(timeSpanSeconds("1.02:03:04.5")).toBe(93_784);
    expect(timeSpanSeconds("nonsense")).toBeNull();
    expect(timeSpanSeconds(null)).toBeNull();
  });

  it("rounds durations for people", () => {
    expect(roughDuration(30, t)).toBe("backlog.duration.underMinute");
    expect(roughDuration(80, t)).toBe('backlog.duration.minutes{"count":1}');
    expect(roughDuration(3 * 3600 + 20 * 60, t)).toBe('backlog.duration.hours{"hours":3,"minutes":20}');
    expect(roughDuration(5 * 86_400, t)).toBe('backlog.duration.days{"count":5}');
  });

  it("title-cases cluster labels, any script", () => {
    expect(titleCase("senior accountant")).toBe("Senior Accountant");
    expect(titleCase("محاسب")).toBe("محاسب");
  });
});
